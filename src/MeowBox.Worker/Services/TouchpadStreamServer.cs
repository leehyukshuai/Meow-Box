using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed class TouchpadStreamServer : IDisposable
{
    public const int DefaultMaxClients = 8;
    private const int WriteTimeoutMs = 2000;
    private const int AcceptRetryBackoffMs = 50;
    private const int DisposeWaitTimeoutMs = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _pipeName;
    private readonly Func<PipeSecurity> _pipeSecurityFactory;
    private readonly SecurityIdentifier _expectedUserSid;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly SemaphoreSlim _clientSlots;
    private readonly ConcurrentDictionary<int, ConnectedClient> _clients = new();
    private readonly Func<TouchpadLiveStateSnapshot> _snapshotProvider;
    private readonly Task _acceptLoopTask;
    private int _nextClientId;
    private int _disposed;

    public TouchpadStreamServer(Func<TouchpadLiveStateSnapshot> snapshotProvider)
        : this(
            TouchpadPipeConstants.PipeName,
            snapshotProvider,
            () => PipeSecurityFactory.Create(),
            IpcPipeSecurity.ResolveInteractiveUserSid(),
            DefaultMaxClients)
    {
    }

    internal TouchpadStreamServer(
        string pipeName,
        Func<TouchpadLiveStateSnapshot> snapshotProvider,
        Func<PipeSecurity>? pipeSecurityFactory = null,
        SecurityIdentifier? expectedUserSid = null,
        int maxClients = DefaultMaxClients)
    {
        _pipeName = pipeName;
        _snapshotProvider = snapshotProvider;
        _pipeSecurityFactory = pipeSecurityFactory ?? (() => PipeSecurityFactory.Create());
        _expectedUserSid = expectedUserSid ?? IpcPipeSecurity.ResolveInteractiveUserSid();
        _clientSlots = new SemaphoreSlim(maxClients, maxClients);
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

        var tasks = new List<Task> { _acceptLoopTask };
        foreach (var client in _clients.Values)
        {
            client.Dispose();
            if (client.PumpTask is not null)
            {
                tasks.Add(client.PumpTask);
            }
        }

        try
        {
            Task.WaitAll(tasks.ToArray(), TimeSpan.FromMilliseconds(DisposeWaitTimeoutMs));
        }
        catch
        {
        }

        _clients.Clear();
        _clientSlots.Dispose();
        _cancellationTokenSource.Dispose();
    }

    public void Broadcast(TouchpadLiveStateSnapshot snapshot)
    {
        foreach (var client in _clients.Values)
        {
            client.TryQueue(snapshot);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            var slotAcquired = false;

            try
            {
                await _clientSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                slotAcquired = true;

                server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.Out,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    0,
                    0,
                    _pipeSecurityFactory());

                using var cancelRegistration = cancellationToken.Register(static state => SafeDisposeStream(state as NamedPipeServerStream), server);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                if (!IpcPipeSecurity.ValidateConnectedClient(
                    server,
                    _expectedUserSid,
                    allowSameSessionAdministrators: true,
                    out _))
                {
                    SafeDisposeStream(server);
                    server = null;
                    ReleaseSlotSafe();
                    slotAcquired = false;
                    continue;
                }

                var connectedStream = server;
                server = null;
                slotAcquired = false;

                var client = new ConnectedClient(Interlocked.Increment(ref _nextClientId), connectedStream, RemoveClient);
                _clients[client.Id] = client;
                client.TryQueue(_snapshotProvider());
                client.Start(cancellationToken);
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

    private void RemoveClient(int id)
    {
        if (_clients.TryRemove(id, out var client))
        {
            client.Dispose();
            ReleaseSlotSafe();
        }
    }

    private void ReleaseSlotSafe()
    {
        try
        {
            _clientSlots.Release();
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

    private sealed class ConnectedClient : IDisposable
    {
        private readonly NamedPipeServerStream _stream;
        private readonly Action<int> _onClosed;
        private readonly Channel<TouchpadLiveStateSnapshot> _channel = Channel.CreateBounded<TouchpadLiveStateSnapshot>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
        private int _disposed;

        public ConnectedClient(int id, NamedPipeServerStream stream, Action<int> onClosed)
        {
            Id = id;
            _stream = stream;
            _onClosed = onClosed;
        }

        public int Id { get; }
        public Task? PumpTask { get; private set; }

        public void Start(CancellationToken cancellationToken)
        {
            PumpTask = Task.Run(() => PumpAsync(cancellationToken));
        }

        public void TryQueue(TouchpadLiveStateSnapshot snapshot)
        {
            _channel.Writer.TryWrite(snapshot);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _channel.Writer.TryComplete();
            SafeDisposeStream(_stream);
        }

        private async Task PumpAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (_channel.Reader.TryRead(out var snapshot))
                    {
                        if (!_stream.IsConnected)
                        {
                            return;
                        }

                        var payload = JsonSerializer.Serialize(snapshot, JsonOptions);
                        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        writeCts.CancelAfter(WriteTimeoutMs);
                        using var abortOnTimeout = writeCts.Token.Register(static state => SafeDisposeStream(state as NamedPipeServerStream), _stream);
                        await IpcPipeFraming.WriteLineAsync(_stream, payload, writeCts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                _onClosed(Id);
            }
        }
    }
}
