using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using MeowBox.Core.Contracts;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Services;

internal sealed class ControllerPipeServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IpcPipeListener _listener;

    public ControllerPipeServer(Func<WorkerNotification, CancellationToken, Task> handler)
        : this(ControllerPipeConstants.PipeName, handler)
    {
    }

    internal ControllerPipeServer(
        string pipeName,
        Func<WorkerNotification, CancellationToken, Task> handler,
        SecurityIdentifier? expectedUserSid = null,
        int maxConcurrentConnections = IpcPipeListener.RequestSlots,
        int maxFrameBytes = IpcPipeFraming.DefaultMaxFrameBytes,
        int readTimeoutMs = 5000,
        int writeTimeoutMs = 5000,
        int handlerTimeoutMs = 10000)
    {
        var user = expectedUserSid ?? IpcPipeSecurity.ResolveInteractiveUserSid();
        _listener = new IpcPipeListener(pipeName, maxConcurrentConnections, () => ControllerPipeSecurityFactory.Create(user),
            user, clientElevated: true, HandleAsync);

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

            var ack = new WorkerNotificationAck { Success = true };
            try
            {
                var request = JsonSerializer.Deserialize<WorkerNotification>(payload, JsonOptions)
                    ?? throw new InvalidDataException("Missing IPC payload.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                deadline.CancelAfter(handlerTimeoutMs);
                var token = deadline.Token;
                await Task.Run(() => handler(request, token), token).WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                ack.Success = false;
            }

            var response = JsonSerializer.Serialize(ack, JsonOptions);
            using var write = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            write.CancelAfter(writeTimeoutMs);
            using var abortWrite = write.Token.Register(stream.Dispose);
            await IpcPipeFraming.WriteLineAsync(stream, response, write.Token, maxFrameBytes).ConfigureAwait(false);
        }
    }

    public void Dispose() => _listener.Dispose();
}
