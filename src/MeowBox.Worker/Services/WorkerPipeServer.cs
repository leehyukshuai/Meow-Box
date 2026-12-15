using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using MeowBox.Core.Contracts;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed record WorkerRequestResult(WorkerResponse Response,
    Action? AfterResponseSent = null, Action? OnResponseFailed = null);

internal sealed class WorkerPipeServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IpcPipeListener _listener;

    public WorkerPipeServer(Func<WorkerRequest, CancellationToken, Task<WorkerRequestResult>> handler)
        : this(WorkerPipeConstants.PipeName, handler)
    {
    }

    internal WorkerPipeServer(
        string pipeName,
        Func<WorkerRequest, CancellationToken, Task<WorkerRequestResult>> handler,
        SecurityIdentifier? expectedUserSid = null,
        int maxConcurrentConnections = IpcPipeListener.RequestSlots,
        int maxFrameBytes = IpcPipeFraming.DefaultMaxFrameBytes,
        int readTimeoutMs = 5000,
        int writeTimeoutMs = 5000,
        int handlerTimeoutMs = 10000)
    {
        var user = expectedUserSid ?? IpcPipeSecurity.ResolveInteractiveUserSid();
        _listener = new IpcPipeListener(pipeName, maxConcurrentConnections, () => PipeSecurityFactory.Create(user),
            user, clientElevated: false, HandleAsync);

        async Task HandleAsync(NamedPipeServerStream stream, CancellationToken shutdown)
        {
            string? payload;
            using (var read = CancellationTokenSource.CreateLinkedTokenSource(shutdown))
            {
                read.CancelAfter(readTimeoutMs);
                using var abort = read.Token.Register(stream.Dispose);
                payload = await IpcPipeFraming.ReadLineBoundedAsync(stream, maxFrameBytes, read.Token).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(payload))
            {
                return;
            }

            WorkerRequestResult result;
            try
            {
                var request = JsonSerializer.Deserialize<WorkerRequest>(payload, JsonOptions)
                    ?? throw new InvalidDataException("Missing IPC payload.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                deadline.CancelAfter(handlerTimeoutMs);
                var token = deadline.Token;
                result = await Task.Run(() => handler(request, token), token).WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                result = new WorkerRequestResult(new WorkerResponse { Success = false, Error = exception.Message });
            }

            try
            {
                var response = JsonSerializer.Serialize(result.Response, JsonOptions);
                using var write = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                write.CancelAfter(writeTimeoutMs);
                using var abort = write.Token.Register(stream.Dispose);
                await IpcPipeFraming.WriteLineAsync(stream, response, write.Token, maxFrameBytes).ConfigureAwait(false);
            }
            catch
            {
                result.OnResponseFailed?.Invoke();
                throw;
            }

            result.AfterResponseSent?.Invoke();
        }
    }

    public void Dispose() => _listener.Dispose();
}
