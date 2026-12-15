using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using MeowBox.Core.Contracts;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed record WorkerRequestResult(WorkerResponse Response, Action? AfterResponseSent = null);

internal sealed class WorkerPipeServer : IDisposable
{
    public const int DefaultMaxConcurrentConnections = 16;
    public const int DefaultReadTimeoutMs = 5000;
    public const int DefaultWriteTimeoutMs = 5000;
    private const int AcceptRetryBackoffMs = 50;
    private const int DisposeWaitTimeoutMs = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _pipeName;
    private readonly Func<WorkerRequest, Task<WorkerRequestResult>> _handler;
    private readonly Func<PipeSecurity> _pipeSecurityFactory;
    private readonly SecurityIdentifier _expectedUserSid;
    private readonly int _maxFrameBytes;
    private readonly int _readTimeoutMs;
    private readonly int _writeTimeoutMs;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly SemaphoreSlim _concurrencyLimiter;
    private readonly ConcurrentDictionary<int, ActiveConnection> _activeConnections = new();
    private readonly Task _acceptLoopTask;
    private int _nextConnectionId;
    private int _disposed;

    public WorkerPipeServer(Func<WorkerRequest, Task<WorkerRequestResult>> handler)
        : this(
            WorkerPipeConstants.PipeName,
            handler,
            () => PipeSecurityFactory.Create(),
            IpcPipeSecurity.ResolveInteractiveUserSid(),
            DefaultMaxConcurrentConnections,
            IpcPipeFraming.DefaultMaxFrameBytes,
            DefaultReadTimeoutMs,
            DefaultWriteTimeoutMs)
    {
    }

    internal WorkerPipeServer(
        string pipeName,
        Func<WorkerRequest, Task<WorkerRequestResult>> handler,
        Func<PipeSecurity>? pipeSecurityFactory = null,
        SecurityIdentifier? expectedUserSid = null,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        int maxFrameBytes = IpcPipeFraming.DefaultMaxFrameBytes,
        int readTimeoutMs = DefaultReadTimeoutMs,
        int writeTimeoutMs = DefaultWriteTimeoutMs)
    {
        _pipeName = pipeName;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _pipeSecurityFactory = pipeSecurityFactory ?? (() => PipeSecurityFactory.Create());
        _expectedUserSid = expectedUserSid ?? IpcPipeSecurity.ResolveInteractiveUserSid();
        _maxFrameBytes = maxFrameBytes;
        _readTimeoutMs = readTimeoutMs;
        _writeTimeoutMs = writeTimeoutMs;
        _concurrencyLimiter = new SemaphoreSlim(maxConcurrentConnections, maxConcurrentConnections);
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cancellationTokenSource.Token));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cancellationTokenSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        var pendingTasks = new List<Task> { _acceptLoopTask };
        foreach (var entry in _activeConnections.Values)
        {
            SafeDisposeStream(entry.Stream);
            if (entry.Task is not null)
            {
                pendingTasks.Add(entry.Task);
            }
        }

        try
        {
            Task.WaitAll(pendingTasks.ToArray(), TimeSpan.FromMilliseconds(DisposeWaitTimeoutMs));
        }
        catch
        {
        }

        _activeConnections.Clear();
        _concurrencyLimiter.Dispose();
        _cancellationTokenSource.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            var slotAcquired = false;

            try
            {
                await _concurrencyLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                slotAcquired = true;

                server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    0,
                    0,
                    _pipeSecurityFactory());

                using var cancelRegistration = cancellationToken.Register(static state => SafeDisposeStream(state as NamedPipeServerStream), server);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                var connectionId = Interlocked.Increment(ref _nextConnectionId);
                var connectedStream = server;
                server = null;
                slotAcquired = false;

                var active = new ActiveConnection(connectedStream);
                _activeConnections[connectionId] = active;
                active.Task = Task.Run(() => HandleConnectionAsync(connectionId, connectedStream, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                SafeDisposeStream(server);
                if (slotAcquired)
                {
                    ReleaseSlotSafe();
                }

                break;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                SafeDisposeStream(server);
                if (slotAcquired)
                {
                    ReleaseSlotSafe();
                }

                break;
            }
            catch
            {
                SafeDisposeStream(server);
                if (slotAcquired)
                {
                    ReleaseSlotSafe();
                }

                try
                {
                    await Task.Delay(AcceptRetryBackoffMs, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleConnectionAsync(int connectionId, NamedPipeServerStream stream, CancellationToken serverCancellationToken)
    {
        Action? afterResponseSent = null;

        try
        {
            if (!IpcPipeSecurity.ValidateConnectedClient(
                stream,
                _expectedUserSid,
                allowSameSessionAdministrators: true,
                out _))
            {
                return;
            }

            string? requestJson;
            using (var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(serverCancellationToken))
            {
                readTimeoutCts.CancelAfter(_readTimeoutMs);
                using var abortOnReadTimeout = readTimeoutCts.Token.Register(static state => SafeDisposeStream(state as NamedPipeServerStream), stream);
                requestJson = await IpcPipeFraming.ReadLineBoundedAsync(stream, _maxFrameBytes, readTimeoutCts.Token).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(requestJson))
            {
                return;
            }

            WorkerResponse response;
            try
            {
                var request = JsonSerializer.Deserialize<WorkerRequest>(requestJson, JsonOptions) ?? new WorkerRequest();
                var result = await _handler(request).ConfigureAwait(false);
                response = result.Response;
                afterResponseSent = result.AfterResponseSent;
            }
            catch (Exception exception)
            {
                response = new WorkerResponse
                {
                    Success = false,
                    Error = exception.Message
                };
            }

            var responseJson = JsonSerializer.Serialize(response, JsonOptions);
            using (var writeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(serverCancellationToken))
            {
                writeTimeoutCts.CancelAfter(_writeTimeoutMs);
                using var abortOnWriteTimeout = writeTimeoutCts.Token.Register(static state => SafeDisposeStream(state as NamedPipeServerStream), stream);
                await IpcPipeFraming.WriteLineAsync(stream, responseJson, writeTimeoutCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            SafeDisposeStream(stream);
            _activeConnections.TryRemove(connectionId, out _);
            ReleaseSlotSafe();

            if (afterResponseSent is not null)
            {
                try
                {
                    afterResponseSent();
                }
                catch
                {
                }
            }
        }
    }

    private void ReleaseSlotSafe()
    {
        try
        {
            _concurrencyLimiter.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private static void SafeDisposeStream(NamedPipeServerStream? stream)
    {
        if (stream is null)
        {
            return;
        }

        try
        {
            stream.Dispose();
        }
        catch
        {
        }
    }

    private sealed class ActiveConnection(NamedPipeServerStream stream)
    {
        public NamedPipeServerStream Stream { get; } = stream;
        public Task? Task { get; set; }
    }
}
