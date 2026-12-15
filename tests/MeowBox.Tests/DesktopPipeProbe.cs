using System.Text.Json;
using MeowBox.Controller.Services;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Tests;

// Launched through the desktop shell. The test runner can be elevated, this child must not be.
internal static class DesktopPipeProbe
{
    public static async Task<int> Main(string[] args)
    {
        if (args is not [var nonce, var parentRole] || !Guid.TryParseExact(nonce, "N", out _))
        {
            return 1;
        }

        var name = "MeowBox.Test." + nonce;
        try
        {
            if (UnelevatedProcessLauncher.IsCurrentProcessElevated())
            {
                throw new InvalidOperationException("Desktop probe was elevated.");
            }

            using var timeout = new CancellationTokenSource(5000);
            var token = timeout.Token;
            var high = bool.Parse(parentRole);
            var notifications = 0;
            using var reverse = new ControllerPipeServer(name + ".controller", (_, _) =>
            {
                Interlocked.Increment(ref notifications);
                return Task.CompletedTask;
            });

            using var touch = await IpcPipeListener.ConnectAsync(name + ".stream", 1, high, token);
            var reader = new IpcPipeFraming.Reader(touch);
            var snapshot = JsonSerializer.Deserialize<TouchpadLiveStateSnapshot>((await reader.ReadAsync(token))!,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (snapshot?.ContactCount != 2)
            {
                throw new InvalidDataException("Missing touchpad frame.");
            }

            var request = new WorkerRequest { Command = WorkerCommandType.GetStatus };
            WorkerResponse? response;
            if (high)
            {
                response = await new WorkerPipeClient(name).SendAsync(request, 3500, token);
            }
            else
            {
                // Medium test hosts cannot impersonate a real elevated Worker.
                using var client = await IpcPipeListener.ConnectAsync(name, 1, false, token);
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                await IpcPipeFraming.WriteLineAsync(client, JsonSerializer.Serialize(request, options), token);
                var line = await IpcPipeFraming.ReadLineBoundedAsync(client, cancellationToken: token);
                response = JsonSerializer.Deserialize<WorkerResponse>(line!, options);
            }

            if (response?.Success != true || notifications != (high ? 1 : 0))
            {
                throw new InvalidOperationException("Unexpected role or notification result.");
            }

            File.WriteAllText("result.tmp", "ok");
        }
        catch (Exception error)
        {
            File.WriteAllText("result.tmp", error.ToString());
        }

        File.Move("result.tmp", "result.txt");
        return 0;
    }
}
