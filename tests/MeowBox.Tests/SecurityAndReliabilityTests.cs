using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using MeowBox.Controller.Services;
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
    public void LaunchConfiguredTarget_UsesSingleAppsFolderTarget()
    {
        var captured = new List<UnelevatedLaunchRequest>();
        var service = new NativeActionService(request =>
        {
            captured.Add(request);
            return (true, string.Empty);
        });

        const string appTarget = @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App";
        service.LaunchConfiguredTarget(appTarget, null);

        var launch = Assert.Single(captured);
        Assert.Equal(appTarget, launch.Target);
        Assert.Null(launch.Arguments);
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
    public void UnelevatedProcessLauncher_RejectsEmptyTargetAndUnsupportedVerb()
    {
        Assert.False(UnelevatedProcessLauncher.TryStart("   ", null, null, "open", 1, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(UnelevatedProcessLauncher.TryStart("test.exe", null, null, "runas", 1, out _));
    }

    [Fact]
    public async Task DesktopChild_StandardTokenAndAllThreeProductionPipeRoles()
    {
        var directory = CreateTempDirectory();
        try
        {
            var nonce = Guid.NewGuid().ToString("N");
            var name = "MeowBox.Test." + nonce;
            var elevated = UnelevatedProcessLauncher.IsCurrentProcessElevated();
            using var stream = new TouchpadStreamServer(name + ".stream",
                () => new TouchpadLiveStateSnapshot { ContactCount = 2 }, maxClients: 1);
            using var worker = new WorkerPipeServer(name, async (request, token) =>
            {
                var reverse = new ControllerPipeClient(name + ".controller");
                var ack = await reverse.SendAsync(new WorkerNotification { Type = WorkerNotificationType.Started }, 1500, token);
                return new WorkerRequestResult(new WorkerResponse
                {
                    Success = request.Command == WorkerCommandType.GetStatus && ack == elevated
                });
            }, maxConcurrentConnections: 1);

            var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
            var dotnet = Path.GetFullPath(Path.Combine(runtime, @"..\..\..\dotnet.exe"));
            var arguments = $"\"{typeof(DesktopPipeProbe).Assembly.Location}\" {nonce} {elevated}";
            Assert.True(UnelevatedProcessLauncher.TryStart(dotnet, arguments, directory, "open", 0, out var error), error);
            var marker = Path.Combine(directory, "result.txt");
            using var timeout = new CancellationTokenSource(10000);
            while (!File.Exists(marker))
            {
                await Task.Delay(30, timeout.Token);
            }

            Assert.Equal("ok", File.ReadAllText(marker));
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(@"shell:AppsFolder\")]
    [InlineData(@"shell:AppsFolder\Example!App /extra")]
    [InlineData("shell:AppsFolder\\App\" /extra")]
    [InlineData(@"shell:AppsFolder\..\App")]
    [InlineData(@"shell:AppsFolder\App!Other!Third")]
    [InlineData(@"shell:AppsFolder\Example!App", "--extra")]
    public void AppsFolder_RejectsMalformedIdentifiersAndArguments(string target, string? arguments = null)
    {
        var service = new NativeActionService(_ => throw new InvalidOperationException("Unexpected launch."));
        Assert.Throws<ArgumentException>(() => service.LaunchConfiguredTarget(target, arguments));
    }

    #endregion

    #region P0 #2: Hardened IPC Pipe ACLs (All 3 Pipes)

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PipeAcl_OnlyCurrentUserHasReadWrite(bool controller)
    {
        var user = IpcPipeSecurity.ResolveInteractiveUserSid();
        var security = controller ? ControllerPipeSecurityFactory.Create() : PipeSecurityFactory.Create();
        var name = "MeowBox.Test.Acl." + Guid.NewGuid().ToString("N");
        using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
        var actual = server.GetAccessControl();
        var rule = Assert.Single(actual.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>());
        Assert.Equal(user, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, rule.PipeAccessRights);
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
                        cfg.Preferences.SwitchToBatteryModeOnDcThresholdPercent = 60;
                        cfg.Preferences.PreferredChargeLimitPercent = 80;
                    });
                }
            });

            await Task.WhenAll(controllerTask, workerTask);

            var finalConfig = controllerConfig.Load();
            Assert.Equal(ThemePreference.Dark, finalConfig.Theme);
            Assert.Equal(1800, finalConfig.Preferences.Osd.DurationMs);
            Assert.Equal(HotkeyActionType.OpenCalculator, finalConfig.Mappings[0].Action.Type);
            Assert.Equal(60, finalConfig.Preferences.SwitchToBatteryModeOnDcThresholdPercent);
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
            (request, _) =>
            {
                if (request.Command == WorkerCommandType.StopWorker)
                {
                    return Task.FromResult(new WorkerRequestResult(
                        new WorkerResponse { Success = true },
                        AfterResponseSent: () => afterAckTcs.TrySetResult(true)));
                }

                return Task.FromResult(new WorkerRequestResult(new WorkerResponse { Success = true }));
            });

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
            (_, _) =>
            {
                Interlocked.Increment(ref handledCount);
                return Task.FromResult(new WorkerRequestResult(new WorkerResponse { Success = true }));
            },
            maxConcurrentConnections: 8,
            readTimeoutMs: 250,
            writeTimeoutMs: 500);

        // Open 2 half-open silent clients that connect and never send anything.
        var silentClients = new List<NamedPipeClientStream>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                using var timeout = new CancellationTokenSource(1500);
                var silent = await IpcPipeListener.ConnectAsync(pipeName, 8, false, timeout.Token);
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
            (_, _) =>
            {
                Interlocked.Increment(ref handlerInvoked);
                return Task.FromResult(new WorkerRequestResult(new WorkerResponse { Success = true }));
            },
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
            () => initialSnapshot);

        await using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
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
        using var cts = new CancellationTokenSource(timeoutMs);
        await using var client = await IpcPipeListener.ConnectAsync(pipeName, IpcPipeListener.RequestSlots, false, cts.Token);
        using var abort = cts.Token.Register(() => { try { client.Dispose(); } catch { } });
        await IpcPipeFraming.WriteLineAsync(client, JsonSerializer.Serialize(request, PipeJsonOptions), cts.Token);
        var line = await IpcPipeFraming.ReadLineBoundedAsync(client, IpcPipeFraming.DefaultMaxFrameBytes, cts.Token);
        return string.IsNullOrWhiteSpace(line)
            ? null
            : JsonSerializer.Deserialize<WorkerResponse>(line, PipeJsonOptions);
    }

    #endregion

    #region P2 #6: Cold Boot vs Sleep/Hibernate Resume Charge Limit Policy

    [Theory]
    [InlineData(true, false, 80)]
    [InlineData(false, true, 100)]
    public async Task PersistChargeLimitOnlyControlsColdBoot(bool isOn, bool reset, int expectedLimit)
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var config = new AppConfigService(tempDir);
            Assert.False(config.Load().Preferences.ResetChargeLimitToFullOnStartup);
            config.Update(c =>
            {
                c.Preferences.PreferredChargeLimitPercent = 80;
                c.Preferences.ResetChargeLimitToFullOnStartup = !isOn;
            });
            var preferences = config.Load().Preferences;
            Assert.Equal(reset, preferences.ResetChargeLimitToFullOnStartup);
            Assert.Equal(isOn, !preferences.ResetChargeLimitToFullOnStartup);

            var store = new WorkerRuntimeStateStore(tempDir);
            store.ObserveBoot("boot:1");
            var hardware = 60;
            var coordinator = new BatteryStartupResumeCoordinator(
                () => hardware, limit => hardware = limit, () => "boot:2", store, settleDelayMs: 0);
            coordinator.SyncConfiguredChargeLimit(preferences.PreferredChargeLimitPercent);
            var result = await coordinator.HandleColdBootStartupAsync(preferences.ResetChargeLimitToFullOnStartup);
            Assert.Equal(reset, result.ColdBootResetExecuted);
            Assert.Equal(expectedLimit, hardware);

            coordinator.ApplyManualChargeLimit(90);
            hardware = 100;
            await coordinator.HandleSystemResumeAsync();
            Assert.Equal(90, hardware);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task ColdBootStartup_WithResetEnabled_ResetsTo100Once_AndDoesNotRepeatOnSameBootRestart()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(tempDir);
            var hardwareLimit = 80;
            var writes = new List<int>();

            // A distinct previous boot proves this is a cold start, not a missing record.
            Assert.Null(store.ObserveBoot("boot:99:0"));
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
            coordinator.ApplyManualChargeLimit(60);
            Assert.Equal(60, hardwareLimit);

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
            coordinator.ApplyManualChargeLimit(90);
            Assert.Equal(90, hardwareLimit);

            releaseDelay.TrySetResult(true);
            var outcome = await resumeTask;

            Assert.False(outcome.HardwareWritten);
            Assert.Equal(90, Assert.Single(writes));
            Assert.Equal(90, hardwareLimit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    #endregion

    [Fact]
    public void ControllerInitialIoFailure_DoesNotSaveFallbackOverConfirmedDiskFields()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new AppConfigService(directory);
            service.Update(config => config.Theme = ThemePreference.Dark);
            var writer = new ControllerConfigWriter(service);
            AppConfiguration ui;
            using (var held = File.Open(service.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                ui = writer.Load();
                writer.SetBaseline(ui);
                Assert.True(writer.IsDegraded);
                Assert.Equal(ThemePreference.System, ui.Theme);
                Assert.False(writer.Capture(ui)());
            }

            ui.Preferences.ShowTrayIcon = false;
            Assert.True(writer.Capture(ui)());
            Assert.False(writer.IsDegraded);
            var latest = service.Load();
            Assert.Equal(ThemePreference.Dark, latest.Theme);
            Assert.False(latest.Preferences.ShowTrayIcon);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public void ControllerCapture_FreezesNestedStateAndRejectsLateWrites()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new AppConfigService(directory);
            var writer = new ControllerConfigWriter(service);
            var ui = writer.Load();
            writer.SetBaseline(ui);
            ui.Theme = ThemePreference.Light;
            var old = writer.Capture(ui);
            ui.Theme = ThemePreference.Dark;
            ui.Preferences.Osd.DurationMs = 1800;
            var current = writer.Capture(ui);
            ui.Preferences.Osd.DurationMs = 200;
            service.Update(latest =>
            {
                latest.Preferences.Osd.SizePercent = 120;
                latest.Preferences.PreferredChargeLimitPercent = 70;
                latest.Mappings[0].Action.Type = HotkeyActionType.OpenCalculator;
            });
            Assert.True(current());
            Assert.False(old());
            var disk = service.Load();
            Assert.Equal(ThemePreference.Dark, disk.Theme);
            Assert.Equal(1800, disk.Preferences.Osd.DurationMs);
            Assert.Equal(120, disk.Preferences.Osd.SizePercent);
            Assert.Equal(70, disk.Preferences.PreferredChargeLimitPercent);
            Assert.Equal(HotkeyActionType.OpenCalculator, disk.Mappings[0].Action.Type);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public void CorruptBackup_SameLengthWrongBytesDoesNotReset()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new AppConfigService(directory, backupCorruptFileAction: (file, copy) =>
                File.WriteAllBytes(copy, new byte[new FileInfo(file).Length]));
            File.WriteAllText(service.ConfigPath, "{invalid");
            Assert.Throws<IOException>(() => service.Update(config => config.Theme = ThemePreference.Dark));
            Assert.Throws<IOException>(() => service.RestoreDefaultFile());
            Assert.Equal("{invalid", File.ReadAllText(service.ConfigPath));
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task PeerCheck_RequiresExactUserAndRoleInBothDirections()
    {
        var name = "MeowBox.Test.Peer." + Guid.NewGuid().ToString("N");
        var user = IpcPipeSecurity.ResolveInteractiveUserSid();
        var other = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        using var timeout = new CancellationTokenSource(2500);
        using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            0, 0, ControllerPipeSecurityFactory.Create());
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await accept;
        var elevated = UnelevatedProcessLauncher.IsCurrentProcessElevated();
        foreach (var stream in new PipeStream[] { server, client })
        {
            using var peer = IpcPipeSecurity.VerifyPeer(stream, user, elevated);
            Assert.NotNull(peer);
            Assert.True(peer.IsAlive);
            Assert.Null(IpcPipeSecurity.VerifyPeer(stream, other, elevated));
            Assert.Null(IpcPipeSecurity.VerifyPeer(stream, user, !elevated));
        }
    }

    [Fact]
    public async Task ControllerNotifications_RejectStandardUserAsWorker()
    {
        var name = "MeowBox.Test.Controller." + Guid.NewGuid().ToString("N");
        var calls = 0;
        using var server = new ControllerPipeServer(name, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        var ok = await new ControllerPipeClient(name).SendAsync(new WorkerNotification { Type = WorkerNotificationType.Started });
        Assert.Equal(UnelevatedProcessLauncher.IsCurrentProcessElevated(), ok);
        Assert.Equal(ok ? 1 : 0, calls);
    }

    [Fact]
    public void StopGate_RejectsSecondStopAndNewMutationsAndCancelsStarted()
    {
        var shutdown = new WorkerShutdown();
        Assert.True(shutdown.TryAccept(WorkerCommandType.SetChargeLimit));
        var startedToken = shutdown.Running;
        Assert.True(shutdown.TryAccept(WorkerCommandType.StopWorker));
        Assert.True(startedToken.IsCancellationRequested);
        Assert.False(shutdown.TryAccept(WorkerCommandType.StopWorker));
        Assert.False(shutdown.TryAccept(WorkerCommandType.AnnounceState));
        Assert.False(shutdown.TryAccept(WorkerCommandType.SetChargeLimit));
    }

    [Fact]
    public async Task Stop_DisconnectedCallerTriggersOnlyDeliveryFailure()
    {
        var name = "MeowBox.Test.Abort." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(3000);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new WorkerPipeServer(name, async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return new WorkerRequestResult(new WorkerResponse { Success = true },
                () => delivered.TrySetResult(true), () => delivered.TrySetResult(false));
        }, maxConcurrentConnections: 1);
        using (var client = await IpcPipeListener.ConnectAsync(name, 1, false, timeout.Token))
        {
            await IpcPipeFraming.WriteLineAsync(client, "{\"command\":\"StopWorker\"}", timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
        }

        release.SetResult();
        Assert.False(await delivered.Task.WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task HandlerTimeout_ReleasesOnlySlotEvenIfHandlerIgnoresCancellation()
    {
        var name = "MeowBox.Test.Handler." + Guid.NewGuid().ToString("N");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken handlerToken = default;
        using var server = new WorkerPipeServer(name, async (request, token) =>
        {
            if (request.Command == WorkerCommandType.ReloadConfig)
            {
                handlerToken = token;
                await release.Task;
            }

            return new WorkerRequestResult(new WorkerResponse { Success = true });
        }, maxConcurrentConnections: 1, handlerTimeoutMs: 150);
        try
        {
            var failed = await SendRawWorkerRequestAsync(name, new WorkerRequest { Command = WorkerCommandType.ReloadConfig }, 2000);
            Assert.False(failed?.Success);
            Assert.True(handlerToken.IsCancellationRequested);
            var next = await SendRawWorkerRequestAsync(name, new WorkerRequest { Command = WorkerCommandType.GetStatus }, 2000);
            Assert.True(next?.Success);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Touchpad_InitialFailureAndIdleDisconnectReleaseSingleSlot()
    {
        var name = "MeowBox.Test.TouchpadSlots." + Guid.NewGuid().ToString("N");
        var calls = 0;
        using var server = new TouchpadStreamServer(name, () =>
            Interlocked.Increment(ref calls) == 1 ? throw new IOException("Initial snapshot failed") :
                new TouchpadLiveStateSnapshot { ContactCount = (byte)calls }, maxClients: 1);
        using var deadline = new CancellationTokenSource(4000);
        for (var i = 1; i <= 3; i++)
        {
            using var client = await IpcPipeListener.ConnectAsync(name, 1, false, deadline.Token);
            var line = await IpcPipeFraming.ReadLineBoundedAsync(client, cancellationToken: deadline.Token);
            if (i == 1)
            {
                Assert.Null(line);
            }
            else
            {
                Assert.Equal(i, JsonSerializer.Deserialize<TouchpadLiveStateSnapshot>(line!, PipeJsonOptions)!.ContactCount);
            }
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Framing_ByteLimitExcludesDelimiterAndPreservesNextFrame(string delimiter)
    {
        var text = new string('x', IpcPipeFraming.DefaultMaxFrameBytes - 3) + "\u4e2d";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text + delimiter + "next\n"));
        var reader = new IpcPipeFraming.Reader(stream);
        Assert.Equal(text, await reader.ReadAsync());
        Assert.Equal("next", await reader.ReadAsync());
        Assert.Null(await reader.ReadAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcPipeFraming.WriteLineAsync(Stream.Null, text + "x"));
        using var invalid = new MemoryStream([0xc0, 0xaf, 0x0a]);
        await Assert.ThrowsAsync<DecoderFallbackException>(() => IpcPipeFraming.ReadLineBoundedAsync(invalid));
    }

    [Fact]
    public async Task TouchpadClient_ConsumesCoalescedFramesAndRejectsOversize()
    {
        using var client = new TouchpadStreamClient();
        var seen = new List<int>();
        client.SnapshotReceived += (_, snapshot) => seen.Add(snapshot.ContactCount);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"contactCount\":1}\r\n{\"contactCount\":2}\n" + new string('x', 262145) + "\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadSnapshotsAsync(stream, CancellationToken.None));
        Assert.Equal([1, 2], seen);
    }

    [Fact]
    public void NativeResume_OneCallbackPerSuspendEvenAfterDelayedUserActivity()
    {
        var count = 0;
        var suspended = 0;
        using var listener = new PowerBroadcastListener(() => count++, () => { }, () => suspended++);
        void Send(int code) => SendMessageW(listener.Handle, 0x0218, code, 0);
        Send(0x04);
        Send(0x12);
        Assert.Equal(1, count);
        Thread.Sleep(3100);
        Send(0x07);
        Assert.Equal(1, count);
        Send(0x04);
        Send(0x07);
        Assert.Equal(2, suspended);
        Assert.Equal(2, count);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wParam, nint lParam);

    [Fact]
    public async Task Startup_OffThenOnInSameBootOrUnreadableRecordDoesNotReset()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(directory);
            var writes = new List<int>();
            BatteryStartupResumeCoordinator Create()
            {
                var instance = new BatteryStartupResumeCoordinator(() => 70, writes.Add, () => "boot:1", store, settleDelayMs: 0);
                instance.SyncConfiguredChargeLimit(70);
                return instance;
            }

            Assert.Null(store.ObserveBoot("boot:0"));
            await Create().HandleColdBootStartupAsync(false);
            Assert.True(File.Exists(store.StatePath));
            await Create().HandleColdBootStartupAsync(true);
            using (var held = File.Open(store.StatePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Create().HandleColdBootStartupAsync(true);
            }

            File.WriteAllText(store.StatePath, "{wrong");
            await Create().HandleColdBootStartupAsync(true);
            Assert.Empty(writes);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Startup_NoPriorBootRecordOnlyEstablishesBaseline()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(directory);
            var writes = new List<int>();
            var coordinator = new BatteryStartupResumeCoordinator(() => 70, writes.Add,
                () => "boot:1", store, settleDelayMs: 0);
            var outcome = await coordinator.HandleColdBootStartupAsync(true);
            Assert.False(outcome.HardwareWritten);
            Assert.Empty(writes);
            Assert.False(store.ObserveBoot("boot:1"));
            coordinator.SyncConfiguredChargeLimit(100);
            await coordinator.HandleColdBootStartupAsync(true);
            Assert.Empty(writes);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Startup_ClaimsBootBeforeHardwareEvenIfWriteFails()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new WorkerRuntimeStateStore(directory);
            Assert.Null(store.ObserveBoot("boot:0"));
            var coordinator = new BatteryStartupResumeCoordinator(() => 70, _ =>
            {
                Assert.Contains("boot:1", File.ReadAllText(store.StatePath));
                throw new IOException("Hardware unavailable");
            }, () => "boot:1", store, settleDelayMs: 0);
            coordinator.SyncConfiguredChargeLimit(70);
            await Assert.ThrowsAsync<IOException>(() => coordinator.HandleColdBootStartupAsync(true));
            Assert.False((await coordinator.HandleColdBootStartupAsync(true)).HardwareWritten);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_ConfigDuringDelayOrManualDuringQueryWins(bool duringDelay)
    {
        var hardware = 100;
        var writes = new List<int>();
        BatteryStartupResumeCoordinator? coordinator = null;
        coordinator = new BatteryStartupResumeCoordinator(() =>
        {
            coordinator!.ApplyManualChargeLimit(70);
            return hardware;
        }, limit =>
        {
            hardware = limit;
            writes.Add(limit);
        }, delayAsync: (_, _) =>
        {
            if (duringDelay)
            {
                hardware = 70;
                coordinator!.SyncConfiguredChargeLimit(70);
            }
            return Task.CompletedTask;
        });
        coordinator.SyncConfiguredChargeLimit(100);
        var outcome = await coordinator.HandleSystemResumeAsync();
        Assert.False(outcome.HardwareWritten);
        Assert.Equal(70, hardware);
        Assert.Equal(70, coordinator.LatestDesiredChargeLimitPercent);
        Assert.DoesNotContain(100, writes);
    }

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
