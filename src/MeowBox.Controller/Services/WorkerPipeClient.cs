using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using MeowBox.Core.Contracts;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Services;

public sealed class WorkerPipeClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _pipeName;
    private readonly int _maxResponseBytes;

    public WorkerPipeClient()
        : this(WorkerPipeConstants.PipeName, IpcPipeFraming.DefaultMaxFrameBytes)
    {
    }

    internal WorkerPipeClient(string pipeName, int maxResponseBytes = IpcPipeFraming.DefaultMaxFrameBytes)
    {
        _pipeName = pipeName;
        _maxResponseBytes = maxResponseBytes;
    }

    public Task<WorkerResponse?> PreviewOsdAsync(
        string? displayMode = null,
        int? durationMs = null,
        int? backgroundOpacityPercent = null,
        int? sizePercent = null,
        string? previewAssetKey = null,
        string? previewLabel = null,
        int timeoutMs = 1000,
        CancellationToken cancellationToken = default)
    {
        return SendAsync(
            new WorkerRequest
            {
                Command = WorkerCommandType.PreviewOsd,
                OsdDisplayMode = displayMode,
                OsdDurationMs = durationMs,
                OsdBackgroundOpacityPercent = backgroundOpacityPercent,
                OsdSizePercent = sizePercent,
                PreviewAssetKey = previewAssetKey,
                PreviewLabel = previewLabel
            },
            timeoutMs,
            cancellationToken);
    }

    public async Task<WorkerResponse?> SendAsync(WorkerRequest request, int timeoutMs = 1500, CancellationToken cancellationToken = default)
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

            var requestJson = JsonSerializer.Serialize(request, JsonOptions);
            await IpcPipeFraming.WriteLineAsync(client, requestJson, token).ConfigureAwait(false);

            var responseJson = await IpcPipeFraming.ReadLineBoundedAsync(client, _maxResponseBytes, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                return null;
            }

            return JsonSerializer.Deserialize<WorkerResponse>(responseJson, JsonOptions);
        }
        catch
        {
            return null;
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
