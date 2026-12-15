using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using MeowBox.Core.Contracts;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed class ControllerPipeClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _pipeName;
    private readonly int _maxResponseBytes;

    public ControllerPipeClient()
        : this(ControllerPipeConstants.PipeName, IpcPipeFraming.DefaultMaxFrameBytes)
    {
    }

    internal ControllerPipeClient(string pipeName, int maxResponseBytes = IpcPipeFraming.DefaultMaxFrameBytes)
    {
        _pipeName = pipeName;
        _maxResponseBytes = maxResponseBytes;
    }

    public async Task<bool> SendAsync(WorkerNotification notification, int timeoutMs = 1200, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadlineCts.CancelAfter(Math.Max(1, timeoutMs));
            var token = deadlineCts.Token;
            using var abortOnTimeout = token.Register(static state => SafeDispose(state as NamedPipeClientStream), client);

            await client.ConnectAsync(token).ConfigureAwait(false);

            var payload = JsonSerializer.Serialize(notification, JsonOptions);
            await IpcPipeFraming.WriteLineAsync(client, payload, token).ConfigureAwait(false);

            var ackJson = await IpcPipeFraming.ReadLineBoundedAsync(client, _maxResponseBytes, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(ackJson))
            {
                return false;
            }

            var ack = JsonSerializer.Deserialize<WorkerNotificationAck>(ackJson, JsonOptions);
            return ack?.Success == true;
        }
        catch
        {
            return false;
        }
    }

    private static void SafeDispose(NamedPipeClientStream? stream)
    {
        try
        {
            stream?.Dispose();
        }
        catch
        {
        }
    }
}
