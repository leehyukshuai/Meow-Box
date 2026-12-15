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
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IpcPipeListener _listener;
    private readonly ConcurrentDictionary<NamedPipeServerStream, Channel<TouchpadLiveStateSnapshot>> _clients = new();

    public TouchpadStreamServer(Func<TouchpadLiveStateSnapshot> snapshotProvider)
        : this(TouchpadPipeConstants.PipeName, snapshotProvider)
    {
    }

    internal TouchpadStreamServer(string pipeName, Func<TouchpadLiveStateSnapshot> snapshotProvider,
        SecurityIdentifier? expectedUserSid = null, int maxClients = IpcPipeListener.StreamSlots)
    {
        var user = expectedUserSid ?? IpcPipeSecurity.ResolveInteractiveUserSid();
        _listener = new IpcPipeListener(pipeName, maxClients, () => PipeSecurityFactory.Create(user),
            user, clientElevated: false, PumpAsync);

        async Task PumpAsync(NamedPipeServerStream pipe, CancellationToken shutdown)
        {
            var updates = Channel.CreateBounded<TouchpadLiveStateSnapshot>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            // EOF or unexpected client data terminates even an idle subscription.
            Task disconnect = pipe.ReadAsync(new byte[1], lifetime.Token).AsTask();
            _clients[pipe] = updates;
            try
            {
                var snapshot = snapshotProvider();
                while (true)
                {
                    using (var write = CancellationTokenSource.CreateLinkedTokenSource(shutdown))
                    {
                        write.CancelAfter(2000);
                        using var abort = write.Token.Register(pipe.Dispose);
                        var payload = JsonSerializer.Serialize(snapshot, JsonOptions);
                        await IpcPipeFraming.WriteLineAsync(pipe, payload, write.Token).ConfigureAwait(false);
                    }

                    var next = updates.Reader.ReadAsync(lifetime.Token).AsTask();
                    if (await Task.WhenAny(disconnect, next).ConfigureAwait(false) == disconnect)
                    {
                        break;
                    }

                    snapshot = await next.ConfigureAwait(false);
                }
            }
            finally
            {
                _clients.TryRemove(pipe, out _);
                lifetime.Cancel();
                await disconnect.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    public void Broadcast(TouchpadLiveStateSnapshot snapshot)
    {
        foreach (var updates in _clients.Values)
        {
            updates.Writer.TryWrite(snapshot);
        }
    }

    public void Dispose() => _listener.Dispose();
}
