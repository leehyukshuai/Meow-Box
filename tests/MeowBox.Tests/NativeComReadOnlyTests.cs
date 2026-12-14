using System.Runtime.InteropServices;
using MeowBox.Core.Services;
using Xunit;

namespace MeowBox.Tests;

public sealed class NativeComReadOnlyTests
{
    [Fact]
    public void RadioCom_ReadOnlyEnumeration_ReturnsValidStatesWithoutMutatingRadios()
    {
        var radios = new List<NativeActionService.IRadioInstance>();
        var queried = 0;
        try
        {
            foreach (var manager in NativeActionService.RadioManagers)
            {
                try
                {
                    NativeActionService.CollectRadios(manager, radios);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
                {
                    // Optional radio classes (such as WWAN) may not exist on desktop/Wi-Fi-only laptops.
                }
            }

            foreach (var radio in radios)
            {
                var hr = radio.GetRadioState(out var state);
                Assert.Equal(0, hr);
                Assert.True((int)state >= 0 && (int)state <= 5);
                queried++;
            }
        }
        finally
        {
            foreach (var radio in radios)
            {
                Marshal.ReleaseComObject(radio);
            }
        }

        Assert.Equal(radios.Count, queried);
    }

    [Fact]
    public async Task InstalledAppService_ReadOnlyShellScan_ReturnsAppsAndCachesResult()
    {
        var service = new InstalledAppService();
        var apps = await service.GetInstalledAppsAsync();
        Assert.NotEmpty(apps);

        var cached = await service.GetInstalledAppsAsync();
        Assert.Same(apps, cached);
    }

    [Fact]
    public void AutostartService_ReadOnlyQuery_SucceedsWithoutThrowing()
    {
        var service = new AutostartService();
        var mode = service.GetStartupMode();
        Assert.True(Enum.IsDefined(typeof(StartupRegistrationMode), mode));
    }
}
