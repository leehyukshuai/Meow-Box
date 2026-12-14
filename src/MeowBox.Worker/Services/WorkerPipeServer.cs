using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using MeowBox.Core.Contracts;

namespace MeowBox.Worker.Services;

internal sealed class WorkerPipeServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Func<WorkerRequest, Task<WorkerResponse>> _handler;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private int _disposed;

    public WorkerPipeServer(Func<WorkerRequest, Task<WorkerResponse>> handler)
    {
        _handler = handler;
        _ = AcceptLoopAsync(_cancellationTokenSource.Token);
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

        try
        {
            Task.WaitAll(_connections.Keys.ToArray(), TimeSpan.FromMilliseconds(250));
        }
        catch
        {
        }

        _cancellationTokenSource.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var server = NamedPipeServerStreamAcl.Create(
                WorkerPipeConstants.PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                PipeSecurityFactory.Create());

            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                var task = HandleConnectionAsync(server, cancellationToken);
                _connections.TryAdd(task, 0);
                _ = task.ContinueWith(
                    static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
                    _connections,
                    TaskScheduler.Default);
            }
            catch (Exception exception)
            {
                server.Dispose();
                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream stream, CancellationToken cancellationToken)
    {
        await using var _ = stream.ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { AutoFlush = true };

        var requestJson = await reader.ReadLineAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(requestJson))
        {
            return;
        }

        WorkerResponse response;
        try
        {
            var request = JsonSerializer.Deserialize<WorkerRequest>(requestJson, JsonOptions) ?? new WorkerRequest();
            response = await _handler(request);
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
        await writer.WriteLineAsync(responseJson);
    }
}
