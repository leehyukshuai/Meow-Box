using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using MeowBox.Worker.Services;
using Xunit;

namespace MeowBox.Tests;

public sealed class SecurityAndReliabilityTests
{
    private static readonly JsonSerializerOptions PipeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    #region P0 #1: Unelevated Application Launching

    [Fact]
    public void LaunchConfiguredTarget_PreservesArgumentsAndWorkingDirectory_ForExecutable()
    {
        var captured = new List<UnelevatedLaunchRequest>();
        var service = new NativeActionService(request =>
        {
            captured.Add(request);
            return (true, string.Empty);
        });

        var tempDir = CreateTempDirectory();
        try
        {
            var fakeExe = Path.Combine(tempDir, "sample-app.exe");
            File.WriteAllText(fakeExe, string.Empty);

            service.LaunchConfiguredTarget($"  {fakeExe}  ", "--flag value");

            var launch = Assert.Single(captured);
            Assert.Equal(fakeExe, launch.Target);
            Assert.Equal("--flag value", launch.Arguments);
            Assert.Equal(tempDir, launch.WorkingDirectory);
            Assert.Equal("open", launch.Verb);
            Assert.Equal(1, launch.ShowCommand);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void LaunchConfiguredTarget_RoutesAppsFolderThroughUnelevatedExplorer()
    {
        var captured = new List<UnelevatedLaunchRequest>();
        var service = new NativeActionService(request =>
        {
            captured.Add(request);
            return (true, string.Empty);
        });

        const string appTarget = @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App";
        service.LaunchConfiguredTarget(appTarget, "--ignored");

        var launch = Assert.Single(captured);
        Assert.Equal("explorer.exe", launch.Target);
        Assert.Equal(appTarget, launch.Arguments);
        Assert.Null(launch.WorkingDirectory);
    }

    [Fact]
    public void LaunchConfiguredTarget_DoesNotFallbackToElevatedStart_WhenUnelevatedShellFails()
    {
        var invocations = 0;
        var service = new NativeActionService(_ =>
        {
            invocations++;
            return (false, "Interactive desktop shell is unavailable.");
        });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            service.LaunchConfiguredTarget("notepad.exe", "test.txt"));

        Assert.Equal(1, invocations);
        Assert.Contains("desktop shell is unavailable", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuiltInLaunches_RouteStrictlyThroughUnelevatedLauncher_WithoutFallback()
    {
        var captured = new List<UnelevatedLaunchRequest>();
        var service = new NativeActionService(request =>
        {
            captured.Add(request);
            return (true, string.Empty);
        });

        service.OpenCalculator();
        service.OpenProjection();
        service.Screenshot();

        Assert.Equal(3, captured.Count);
        Assert.Equal("calc.exe", captured[0].Target);
        Assert.Equal(@"C:\Windows\System32\DisplaySwitch.exe", captured[1].Target);
        Assert.Equal("ms-screenclip:", captured[2].Target);

        var failingService = new NativeActionService(_ => (false, "Shell elevated"));
        Assert.Throws<InvalidOperationException>(() => failingService.OpenCalculator());
        Assert.Throws<InvalidOperationException>(() => failingService.OpenProjection());
        Assert.Throws<InvalidOperationException>(() => failingService.Screenshot());
    }

    [Fact]
    public void UnelevatedProcessLauncher_RejectsEmptyTarget_AndValidatesInteractiveShell()
    {
        Assert.False(UnelevatedProcessLauncher.TryStart("   ", null, null, "open", 1, out var err));
        Assert.False(string.IsNullOrWhiteSpace(err));

        // On an interactive Windows desktop session, explorer.exe runs in the same session unelevated.
        if (Environment.UserInteractive)
        {
            Assert.True(UnelevatedProcessLauncher.TryValidateSameSessionUnelevatedShell(out var shellErr), shellErr);

            var marker = Path.Combine(Path.GetTempPath(), "meowbox-unelev-" + Guid.NewGuid().ToString("N") + ".txt");
            var beforePids = Process.GetProcessesByName("PING").Select(p => p.Id).ToHashSet();
            Process? spawned = null;
            try
            {
                var ok = UnelevatedProcessLauncher.TryStart(
                    target: Path.Combine(Environment.SystemDirectory, "PING.EXE"),
                    arguments: "-n 5 127.0.0.1",
                    workingDirectory: Path.GetTempPath(),
                    verb: "open",
                    showCommand: 0,
                    out var launchErr);
                Assert.True(ok, launchErr);

                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2500 && spawned is null)
                {
                    spawned = Process.GetProcessesByName("PING").FirstOrDefault(p => !beforePids.Contains(p.Id));
                    if (spawned is null)
                    {
                        Thread.Sleep(50);
                    }
                }

                Assert.NotNull(spawned);
                Assert.True(UnelevatedProcessLauncher.TryIsProcessElevated(unchecked((uint)spawned!.Id), out var isChildElevated));
                Assert.False(isChildElevated);
            }
            finally
            {
                try
                {
                    if (spawned is { HasExited: false })
                    {
                        spawned.Kill();
                    }
                }
                catch
                {
                }

                spawned?.Dispose();
                if (File.Exists(marker))
                {
                    File.Delete(marker);
                }
            }
        }
    }

    #endregion

    #region P0 #2: Hardened IPC Pipe ACLs (All 3 Pipes)

    [Fact]
    public void WorkerAndTouchpadPipeSecurity_HasNoBroadPrincipal_AndClientHasNoCreateNewInstance()
    {
        var userSid = IpcPipeSecurity.ResolveInteractiveUserSid();
        var security = PipeSecurityFactory.Create(userSid);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        AssertNoBroadPrincipals(rules);

        var clientRules = rules.Where(rule => rule.IdentityReference.Equals(userSid)).ToList();
        Assert.NotEmpty(clientRules);
        foreach (var clientRule in clientRules)
        {
            Assert.Equal(AccessControlType.Allow, clientRule.AccessControlType);
            Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, clientRule.PipeAccessRights);
            Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
            Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        }

        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        Assert.Contains(rules, r => r.IdentityReference.Equals(adminSid) && r.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
    }

    [Fact]
    public void ControllerPipeSecurity_HasNoBroadPrincipal_AndClientAdminsHaveNoCreateNewInstance()
    {
        var userSid = IpcPipeSecurity.ResolveInteractiveUserSid();
        var security = IpcPipeSecurity.CreateControllerPipeSecurity(userSid);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        AssertNoBroadPrincipals(rules);

        var serverRules = rules.Where(rule => rule.IdentityReference.Equals(userSid)).ToList();
        Assert.NotEmpty(serverRules);
        Assert.All(serverRules, r => Assert.True(r.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance)));

        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        foreach (var clientSid in new[] { adminSid, systemSid })
        {
            var clientRule = Assert.Single(rules, r => r.IdentityReference.Equals(clientSid));
            Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, clientRule.PipeAccessRights);
            Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
            Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        }
    }

    private static void AssertNoBroadPrincipals(IEnumerable<PipeAccessRule> rules)
    {
        var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var anonymous = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);

        foreach (var rule in rules)
        {
            Assert.NotEqual(authUsers, rule.IdentityReference);
            Assert.NotEqual(everyone, rule.IdentityReference);
            Assert.NotEqual(anonymous, rule.IdentityReference);
        }
    }

    #endregion

    #region P1 #3: Config Safety (Mutex, Backup, Transient Read Protection, Merged Update)

    [Fact]
    public void CorruptConfigJson_IsBackedUpBeforeResettingToDefaults()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var service = new AppConfigService(tempDir);
            const string corruptPayload = "{ \"Theme\": \"Dark\", BROKEN_JSON";
            File.WriteAllText(service.ConfigPath, corruptPayload, Encoding.UTF8);

            var loaded = service.Load();

            Assert.NotNull(loaded);
            var backups = Directory.GetFiles(tempDir, "config.corrupt-*.json");
            var backupFile = Assert.Single(backups);
            Assert.Equal(corruptPayload, File.ReadAllText(backupFile, Encoding.UTF8));

            // Restored config.json is now valid JSON.
            using var parsed = JsonDocument.Parse(File.ReadAllText(service.ConfigPath, Encoding.UTF8));
            Assert.True(parsed.RootElement.TryGetProperty("Theme", out _));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void CorruptConfigJson_WhenBackupFails_NeverOverwritesOriginal()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var service = new AppConfigService(
                tempDir,
                backupCorruptFileAction: (_, _) => throw new IOException("Simulated disk full during backup."));
            const string corruptPayload = "{ \"Broken\": [1, 2, ";
            File.WriteAllText(service.ConfigPath, corruptPayload, Encoding.UTF8);

            Assert.Throws<IOException>(() => service.Load());

            // Original corrupt file MUST remain intact!
            Assert.Equal(corruptPayload, File.ReadAllText(service.ConfigPath, Encoding.UTF8));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void TransientReadIoFailure_DoesNotOverwriteDisk_AndTryLoadReturnsFalse()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var service = new AppConfigService(tempDir);
            var initial = service.Load();
            initial.Theme = ThemePreference.Dark;
            initial.Preferences.PreferredChargeLimitPercent = 80;
            service.Save(initial);
            var originalContent = File.ReadAllText(service.ConfigPath, Encoding.UTF8);

            // Hold an exclusive lock on config.json to simulate a transient sharing violation.
            using (var exclusiveLock = new FileStream(service.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var ok = service.TryLoad(out var loaded, out var error);
                Assert.False(ok);
                Assert.Null(loaded);
                Assert.NotNull(error);
            }

            // Disk file must remain completely untouched after transient read failure.
            Assert.Equal(originalContent, File.ReadAllText(service.ConfigPath, Encoding.UTF8));
            Assert.True(service.TryLoad(out var recovered, out _));
            Assert.Equal(80, recovered!.Preferences.PreferredChargeLimitPercent);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task AlternatingUpdates_MergeDistinctFieldsWithoutOverwritingEachOther()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var controllerConfig = new AppConfigService(tempDir);
            var workerConfig = new AppConfigService(tempDir);
            _ = controllerConfig.Load();

            var controllerTask = Task.Run(() =>
            {
                for (var i = 0; i < 15; i++)
                {
                    controllerConfig.Update(cfg =>
                    {
                        cfg.Theme = ThemePreference.Dark;
                        cfg.Preferences.Osd.DurationMs = 1800;
                        cfg.Mappings[0].Action.Type = HotkeyActionType.OpenCalculator;
                    });
                }
            });

            var workerTask = Task.Run(() =>
            {
                for (var i = 0; i < 15; i++)
                {
                    workerConfig.Update(cfg =>
                    {
                        cfg.Preferences.PreferredPerformanceModeKey = BatteryControlCatalog.Silent;
                        cfg.Preferences.PreferredChargeLimitPercent = 80;
                    });
                }
            });

            await Task.WhenAll(controllerTask, workerTask);

            var finalConfig = controllerConfig.Load();
            Assert.Equal(ThemePreference.Dark, finalConfig.Theme);
            Assert.Equal(1800, finalConfig.Preferences.Osd.DurationMs);
            Assert.Equal(HotkeyActionType.OpenCalculator, finalConfig.Mappings[0].Action.Type);
            Assert.Equal(BatteryControlCatalog.Silent, finalConfig.Preferences.PreferredPerformanceModeKey);
            Assert.Equal(80, finalConfig.Preferences.PreferredChargeLimitPercent);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    #endregion

    #region P1 #4 & P1 #5: Full-Deadline Timeouts, Orderly Stop, Concurrency, Bounded Frames, Bounded OSD

    [Fact]
    public async Task PipeClient_ConnectedSilentServer_TimesOutWithinTotalDeadline()
    {
        var pipeName = "MeowBox.Test.Silent." + Guid.NewGuid().ToString("N");
        using var silentServer = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            IpcPipeSecurity.CreateControllerPipeSecurity());

        var acceptTask = silentServer.WaitForConnectionAsync();
        var client = new ControllerPipeClient(pipeName);

        var sw = Stopwatch.StartNew();
        var result = await client.SendAsync(new WorkerNotification { Type = WorkerNotificationType.Stopped }, timeoutMs: 250);
        sw.Stop();

        Assert.False(result);
        Assert.InRange(sw.ElapsedMilliseconds, 150, 1500);
        await acceptTask;
    }

    [Fact]
    public async Task WorkerPipeServer_StopWorker_FlushesAckBeforeRunningAfterResponseSent()
    {
        var pipeName = "MeowBox.Test.StopOrder." + Guid.NewGuid().ToString("N");
        var afterAckTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var server = new WorkerPipeServer(
            pipeName,
            request =>
            {
                if (request.Command == WorkerCommandType.StopWorker)
                {
                    return Task.FromResult(new WorkerRequestResult(
                        new WorkerResponse { Success = true },
                        AfterResponseSent: () => afterAckTcs.TrySetResult(true)));
                }

                return Task.FromResult(new WorkerRequestResult(new WorkerResponse { Success = true }));
            },
            pipeSecurityFactory: () => IpcPipeSecurity.CreateControllerPipeSecurity());

        var response = await SendRawWorkerRequestAsync(pipeName, new WorkerRequest { Command = WorkerCommandType.StopWorker }, timeoutMs: 2000);
        Assert.NotNull(response);
        Assert.True(response!.Success);

        var callbackRan = await Task.WhenAny(afterAckTcs.Task, Task.Delay(1000)) == afterAckTcs.Task;
        Assert.True(callbackRan);
    }

    [Fact]
    public void WorkerOsdService_Dispose_CompletesQuicklyWithoutHanging()
    {
        var errors = new List<string>();
        var osd = new WorkerOsdService(err => errors.Add(err));

        var sw = Stopwatch.StartNew();
        osd.Dispose();
        sw.Stop();

        Assert.Empty(errors);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"WorkerOsdService.Dispose took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task WorkerPipeServer_HandlesConcurrentBurst_AndIsolatesSlowHalfOpenClients()
    {
        var pipeName = "MeowBox.Test.Concurrent." + Guid.NewGuid().ToString("N");
        var handledCount = 0;

        using var server = new WorkerPipeServer(
            pipeName,
            _ =>
            {
                Interlocked.Increment(ref handledCount);
                return Task.FromResult(new WorkerRequestResult(new WorkerResponse { Success = true }));
            },
            pipeSecurityFactory: () => IpcPipeSecurity.CreateControllerPipeSecurity(),
            maxConcurrentConnections: 8,
            readTimeoutMs: 250,
            writeTimeoutMs: 500);

        // Open 2 half-open silent clients that connect and never send anything.
        var silentClients = new List<NamedPipeClientStream>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var silent = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                await silent.ConnectAsync(1500);
                silentClients.Add(silent);
            }

            // Fire 20 normal concurrent clients while silent clients are connected.
            var normalTasks = Enumerable.Range(0, 20)
                .Select(_ => SendRawWorkerRequestAsync(pipeName, new WorkerRequest { Command = WorkerCommandType.GetStatus }, timeoutMs: 3000))
                .ToArray();

            var responses = await Task.WhenAll(normalTasks);
            Assert.All(responses, r => Assert.True(r?.Success == true));
            Assert.Equal(20, Volatile.Read(ref handledCount));
        }
        finally
        {
            foreach (var c in silentClients)
            {
                c.Dispose();
            }
        }
    }

    [Fact]
    public async Task WorkerPipeServer_RejectsOversizedFrame_AndDisposesPromptlyWithBlockedClient()
    {
        var pipeName = "MeowBox.Test.FrameAndDispose." + Guid.NewGuid().ToString("N");
        var handlerInvoked = 0;

        var server = new WorkerPipeServer(
            pipeName,
            _ =>
            {
                Interlocked.Increment(ref handlerInvoked);
                return Task.FromResult(new WorkerRequestResult(new WorkerResponse { Success = true }));
            },
            pipeSecurityFactory: () => IpcPipeSecurity.CreateControllerPipeSecurity(),
            maxFrameBytes: 512,
            readTimeoutMs: 3000,
            writeTimeoutMs: 1000);

        try
        {
            // Send an oversized 4 KB frame -> server must reject without invoking handler.
            await using (var oversizedClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                await oversizedClient.ConnectAsync(1500);
                var oversized = new string('A', 4096);
                try
                {
                    await IpcPipeFraming.WriteLineAsync(oversizedClient, oversized);
                    var reply = await IpcPipeFraming.ReadLineBoundedAsync(oversizedClient, 512);
                    Assert.Null(reply);
                }
                catch (IOException)
                {
                    // Broken pipe expected when server disconnects oversized frame immediately.
                }
            }

            Assert.Equal(0, Volatile.Read(ref handlerInvoked));

            // Keep a silent client connected and verify Dispose returns promptly instead of hanging for 3000ms.
            await using var hangingClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await hangingClient.ConnectAsync(1500);

            var sw = Stopwatch.StartNew();
            server.Dispose();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 1000, $"WorkerPipeServer.Dispose took {sw.ElapsedMilliseconds}ms with blocked client.");
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task TouchpadStreamServer_ValidatesSameSessionClient_StreamsSnapshot_AndDisposesPromptly()
    {
        var pipeName = "MeowBox.Test.TouchpadStream." + Guid.NewGuid().ToString("N");
        var initialSnapshot = new TouchpadLiveStateSnapshot
        {
            IsRegistered = true,
            DeviceName = "TestTouchpad",
            ContactCount = 1
        };

        using var server = new TouchpadStreamServer(
            pipeName,
            () => initialSnapshot,
            pipeSecurityFactory: () => IpcPipeSecurity.CreateControllerPipeSecurity());

        await using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.In,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);

        using var cts = new CancellationTokenSource(2000);
        await client.ConnectAsync(cts.Token);
        using var reader = new StreamReader(client);
        var line = await reader.ReadLineAsync(cts.Token);

        Assert.False(string.IsNullOrWhiteSpace(line));
        var received = JsonSerializer.Deserialize<TouchpadLiveStateSnapshot>(line!, PipeJsonOptions);
        Assert.NotNull(received);
        Assert.True(received!.IsRegistered);
        Assert.Equal("TestTouchpad", received.DeviceName);

        var sw = Stopwatch.StartNew();
        server.Dispose();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"TouchpadStreamServer.Dispose took {sw.ElapsedMilliseconds}ms");
    }

    private static async Task<WorkerResponse?> SendRawWorkerRequestAsync(string pipeName, WorkerRequest request, int timeoutMs)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var cts = new CancellationTokenSource(timeoutMs);
        using var abort = cts.Token.Register(() => { try { client.Dispose(); } catch { } });
        await client.ConnectAsync(cts.Token);
        await IpcPipeFraming.WriteLineAsync(client, JsonSerializer.Serialize(request, PipeJsonOptions), cts.Token);
        var line = await IpcPipeFraming.ReadLineBoundedAsync(client, IpcPipeFraming.DefaultMaxFrameBytes, cts.Token);
        return string.IsNullOrWhiteSpace(line)
            ? null
            : JsonSerializer.Deserialize<WorkerResponse>(line, PipeJsonOptions);
    }

    #endregion

    #region P2 #6: Cold Boot vs Sleep/Hibernate Resume Charge Limit Policy

    [Fact]
    public async Task ColdBootStartup_WithResetEnabled_ResetsTo100Once_AndDoesNotRepeatOnSameBootRestart()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(tempDir);
            var hardwareLimit = 80;
            var writes = new List<int>();

            // First Worker startup on cold boot "boot:100:1".
            var firstBoot = new BatteryStartupResumeCoordinator(
                queryHardwareChargeLimit: () => hardwareLimit,
                applyHardwareChargeLimit: p => { hardwareLimit = p; writes.Add(p); },
                bootIdProvider: () => "boot:100:1",
                stateStore: store,
                delayAsync: (_, _) => Task.CompletedTask,
                settleDelayMs: 0);
            firstBoot.SyncConfiguredChargeLimit(80);

            var outcome1 = await firstBoot.HandleColdBootStartupAsync(resetChargeLimitToFullOnStartup: true);
            Assert.True(outcome1.ColdBootResetExecuted);
            Assert.Equal(100, hardwareLimit);
            Assert.Single(writes, 100);

            // User later sets charge limit to 70%, then Worker restarts within the SAME boot ("boot:100:1").
            hardwareLimit = 70;
            var secondStartSameBoot = new BatteryStartupResumeCoordinator(
                queryHardwareChargeLimit: () => hardwareLimit,
                applyHardwareChargeLimit: p => { hardwareLimit = p; writes.Add(p); },
                bootIdProvider: () => "boot:100:1",
                stateStore: store,
                delayAsync: (_, _) => Task.CompletedTask,
                settleDelayMs: 0);
            secondStartSameBoot.SyncConfiguredChargeLimit(70);

            var outcome2 = await secondStartSameBoot.HandleColdBootStartupAsync(resetChargeLimitToFullOnStartup: true);
            Assert.False(outcome2.ColdBootResetExecuted);
            Assert.Equal(70, hardwareLimit);
            Assert.Single(writes); // Must NOT reset back to 100% on same-boot restart!

            // Next real cold boot ("boot:101:2") DOES reset once to 100%.
            var nextRealBoot = new BatteryStartupResumeCoordinator(
                queryHardwareChargeLimit: () => hardwareLimit,
                applyHardwareChargeLimit: p => { hardwareLimit = p; writes.Add(p); },
                bootIdProvider: () => "boot:101:2",
                stateStore: store,
                delayAsync: (_, _) => Task.CompletedTask,
                settleDelayMs: 0);
            nextRealBoot.SyncConfiguredChargeLimit(70);

            var outcome3 = await nextRealBoot.HandleColdBootStartupAsync(resetChargeLimitToFullOnStartup: true);
            Assert.True(outcome3.ColdBootResetExecuted);
            Assert.Equal(100, hardwareLimit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task SystemResume_WithResetEnabled_NeverResetsTo100_AndPreservesPreSleepLimit()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(tempDir);
            var hardwareLimit = 80;
            var writes = new List<int>();

            var coordinator = new BatteryStartupResumeCoordinator(
                queryHardwareChargeLimit: () => hardwareLimit,
                applyHardwareChargeLimit: p => { hardwareLimit = p; writes.Add(p); },
                bootIdProvider: () => "boot:200:1",
                stateStore: store,
                delayAsync: (_, _) => Task.CompletedTask,
                settleDelayMs: 0);
            coordinator.SyncConfiguredChargeLimit(80);

            // Simulate sleep/hibernate where hardware kept 80%.
            var outcomeNoDrift = await coordinator.HandleSystemResumeAsync();
            Assert.False(outcomeNoDrift.ColdBootResetExecuted);
            Assert.False(outcomeNoDrift.HardwareWritten);
            Assert.Equal(80, hardwareLimit);
            Assert.Empty(writes);

            // Simulate sleep/hibernate where EC drifted hardware to 100% -> resume restores pre-sleep 80%, NOT 100%!
            hardwareLimit = 100;
            var outcomeWithDrift = await coordinator.HandleSystemResumeAsync();
            Assert.False(outcomeWithDrift.ColdBootResetExecuted);
            Assert.True(outcomeWithDrift.HardwareWritten);
            Assert.Equal(80, outcomeWithDrift.AppliedChargeLimitPercent);
            Assert.Equal(80, hardwareLimit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task TrayChargeLimitChange_PersistsAcrossSystemResume_WithoutBeingOverwrittenByStaleValue()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(tempDir);
            var hardwareLimit = 80;
            var writes = new List<int>();

            var coordinator = new BatteryStartupResumeCoordinator(
                queryHardwareChargeLimit: () => hardwareLimit,
                applyHardwareChargeLimit: p => { hardwareLimit = p; writes.Add(p); },
                bootIdProvider: () => "boot:300:1",
                stateStore: store,
                delayAsync: (_, _) => Task.CompletedTask,
                settleDelayMs: 0);
            coordinator.SyncConfiguredChargeLimit(80);

            // User switches charge limit to 60% from tray right before sleeping.
            coordinator.RecordManualChargeLimitChange(60);
            hardwareLimit = 60;

            // EC resets to 100% during sleep; resume must restore the tray-selected 60%, never stale 80% or 100%.
            hardwareLimit = 100;
            var outcome = await coordinator.HandleSystemResumeAsync();

            Assert.True(outcome.HardwareWritten);
            Assert.Equal(60, outcome.AppliedChargeLimitPercent);
            Assert.Equal(60, hardwareLimit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task ManualChargeLimitChangeDuringResumeDelay_IsNotOverwrittenByResumeRestore()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(tempDir);
            var hardwareLimit = 100;
            var writes = new List<int>();
            var delayStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var coordinator = new BatteryStartupResumeCoordinator(
                queryHardwareChargeLimit: () => hardwareLimit,
                applyHardwareChargeLimit: p => { hardwareLimit = p; writes.Add(p); },
                bootIdProvider: () => "boot:400:1",
                stateStore: store,
                delayAsync: async (_, ct) =>
                {
                    delayStarted.TrySetResult(true);
                    await releaseDelay.Task.WaitAsync(ct);
                },
                settleDelayMs: 2000);
            coordinator.SyncConfiguredChargeLimit(80);

            var resumeTask = coordinator.HandleSystemResumeAsync();
            await delayStarted.Task;

            // During the 2-second resume delay, user manually selects 90%.
            coordinator.RecordManualChargeLimitChange(90);
            hardwareLimit = 90;

            releaseDelay.TrySetResult(true);
            var outcome = await resumeTask;

            Assert.False(outcome.HardwareWritten);
            Assert.Empty(writes);
            Assert.Equal(90, hardwareLimit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    #endregion

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "MeowBox.Tests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
