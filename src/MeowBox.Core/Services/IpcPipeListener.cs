using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace MeowBox.Core.Services;

// Secondary instances of the same name would require granting CreateNewInstance to the
// shared user SID. Each slot instead exclusively owns one name, including the original at slot 0.
public sealed class IpcPipeListener : IDisposable
{
    public const int RequestSlots = 16;
    public const int StreamSlots = 8;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _listeners;
    private int _disposed;

    public IpcPipeListener(string name, int slots, Func<PipeSecurity> security, SecurityIdentifier expectedUser,
        bool clientElevated, Func<NamedPipeServerStream, CancellationToken, Task> handle)
    {
        var token = _shutdown.Token;
        _listeners = Enumerable.Range(0, slots).Select(i => Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = NamedPipeServerStreamAcl.Create(SlotName(name, i), PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                        0, 0, security());
                    using var abort = token.Register(pipe.Dispose);
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var peer = IpcPipeSecurity.VerifyPeer(pipe, expectedUser, clientElevated);
                    if (peer is not null)
                    {
                        await handle(pipe, token).ConfigureAwait(false);
                    }
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    // A failed create, handshake or handler must not retire the slot.
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }
        })).ToArray();
    }

    private static string SlotName(string name, int slot) => slot == 0 ? name : $"{name}.{slot}";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WaitNamedPipe(string name, uint timeout);

    public static async Task<NamedPipeClientStream> ConnectAsync(string name, int slots,
        bool serverElevated, CancellationToken token)
    {
        // Keep the availability scan off the caller's STA and avoid exception storms when a peer is offline.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var user = IpcPipeSecurity.ResolveInteractiveUserSid();
        while (true)
        {
            for (var i = 0; i < slots; i++)
            {
                token.ThrowIfCancellationRequested();
                var slot = SlotName(name, i);
                if (!WaitNamedPipe(@"\\.\pipe\" + slot, 1))
                {
                    continue;
                }

                var client = new NamedPipeClientStream(".", slot, PipeDirection.InOut,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                var connected = false;
                try
                {
                    await client.ConnectAsync(1, token).ConfigureAwait(false);
                    using var peer = IpcPipeSecurity.VerifyPeer(client, user, serverElevated);
                    if (peer is not null)
                    {
                        connected = true;
                        return client;
                    }
                }
                catch (TimeoutException)
                {
                }
                finally
                {
                    if (!connected)
                    {
                        client.Dispose();
                    }
                }
            }

            await Task.Delay(15, token).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();
        Task.WaitAll(_listeners, 500);
        _shutdown.Dispose();
    }
}
