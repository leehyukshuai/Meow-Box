using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MeowBox.Controller.Services;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Windows.System;

namespace MeowBox.Controller.Views;

public sealed partial class SettingsPage : Page
{
    private static readonly Uri GitHubRepositoryUri = new("https://github.com/leehyukshuai/Meow-Box");
    private static readonly Uri BilibiliHomeUri = new("https://space.bilibili.com/687988554");

    private bool _isLoading = true;
    private CancellationTokenSource? _osdPreviewDebounceCts;

    public MeowBoxController Controller => App.Controller;

    public string AppVersion => $"v{typeof(App).Assembly.GetName().Version!.ToString(3)}";

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = Controller;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Controller.PropertyChanged += OnControllerPropertyChanged;
        SyncState();
        _ = Controller.RefreshAutostartStateAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        SettingsRowCat.IsActive = false;
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        CancelPendingOsdPreview();
        Controller.FlushPendingSaves();
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeowBoxController.ThemePreference) or
            nameof(MeowBoxController.LanguagePreference) or
            nameof(MeowBoxController.AutostartEnabled) or
            nameof(MeowBoxController.AutostartBusy) or
            nameof(MeowBoxController.TrayIconEnabled) or
            nameof(MeowBoxController.TrayQuickHubEnabled) or
            nameof(MeowBoxController.ShowEasterEggs) or
            nameof(MeowBoxController.OsdDurationMs) or
            nameof(MeowBoxController.OsdDisplayMode) or
            nameof(MeowBoxController.OsdBackgroundOpacityPercent) or
            nameof(MeowBoxController.OsdSizePercent) or
            nameof(MeowBoxController.CapsLockOsdEnabled))
        {
            DispatcherQueue.TryEnqueue(SyncState);
        }
    }

    private void SyncState()
    {
        _isLoading = true;
        try
        {
            SelectComboItem(ThemeComboBox, Controller.ThemePreference);
            SelectComboItem(LanguageComboBox, Controller.LanguagePreference);
            SelectComboItem(OsdDisplayModeComboBox, Controller.OsdDisplayMode);
            AutostartToggleSwitch.IsOn = Controller.AutostartEnabled;
            AutostartToggleSwitch.IsEnabled = !Controller.AutostartBusy;
            TrayIconToggleSwitch.IsOn = Controller.TrayIconEnabled;
            TrayQuickHubToggleSwitch.IsEnabled = Controller.TrayIconEnabled;
            TrayQuickHubToggleSwitch.IsOn = Controller.TrayQuickHubEnabled;
            ShowEasterEggsToggleSwitch.IsOn = Controller.ShowEasterEggs;
            if (SettingsRowCat.IsActive != Controller.ShowEasterEggs)
            {
                SettingsRowCat.Visibility = Controller.ShowEasterEggs ? Visibility.Visible : Visibility.Collapsed;
                SettingsRowCat.IsActive = Controller.ShowEasterEggs;
            }
            OsdDurationSlider.Value = Controller.OsdDurationMs;
            OsdOpacitySlider.Value = Controller.OsdBackgroundOpacityPercent;
            OsdSizeSlider.Value = Controller.OsdSizePercent;
            UpdateOsdReadouts(Controller.OsdDurationMs, Controller.OsdBackgroundOpacityPercent, Controller.OsdSizePercent);
            CapsLockOsdToggleSwitch.IsOn = Controller.CapsLockOsdEnabled;
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void UpdateOsdReadouts(int durationMs, int opacityPercent, int sizePercent)
    {
        OsdDurationValueText.Text = string.Format(CultureInfo.CurrentCulture, "{0} ms", durationMs);
        OsdOpacityValueText.Text = string.Format(CultureInfo.CurrentCulture, "{0}%", opacityPercent);
        OsdSizeValueText.Text = string.Format(CultureInfo.CurrentCulture, "{0}%", sizePercent);
    }

    private void ApplyOsdSettingsFromControls()
    {
        if (_isLoading)
        {
            return;
        }

        var displayMode = (OsdDisplayModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? OsdDisplayMode.IconOnly;
        var durationMs = OsdPreferences.NormalizeDuration((int)Math.Round(OsdDurationSlider.Value));
        var backgroundOpacityPercent = OsdPreferences.NormalizeOpacity((int)Math.Round(OsdOpacitySlider.Value));
        var sizePercent = OsdPreferences.NormalizeSize((int)Math.Round(OsdSizeSlider.Value));

        UpdateOsdReadouts(durationMs, backgroundOpacityPercent, sizePercent);

        if (string.Equals(displayMode, Controller.OsdDisplayMode, StringComparison.OrdinalIgnoreCase) &&
            durationMs == Controller.OsdDurationMs &&
            backgroundOpacityPercent == Controller.OsdBackgroundOpacityPercent &&
            sizePercent == Controller.OsdSizePercent)
        {
            return;
        }

        Controller.ScheduleApplyOsdPreferences(
            durationMs,
            displayMode,
            backgroundOpacityPercent,
            sizePercent);
        ScheduleOsdPreview(displayMode, durationMs, backgroundOpacityPercent, sizePercent);
    }

    private void ScheduleOsdPreview(string displayMode, int durationMs, int backgroundOpacityPercent, int sizePercent)
    {
        if (!Controller.ServiceRunning)
        {
            return;
        }

        CancelPendingOsdPreview();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _osdPreviewDebounceCts = cts;
        _ = PreviewOsdAfterDelayAsync(cts, token, displayMode, durationMs, backgroundOpacityPercent, sizePercent);
    }

    private async Task PreviewOsdAfterDelayAsync(
        CancellationTokenSource cts,
        CancellationToken token,
        string displayMode,
        int durationMs,
        int backgroundOpacityPercent,
        int sizePercent)
    {
        try
        {
            await Task.Delay(150, token);
            if (token.IsCancellationRequested || !Controller.ServiceRunning)
            {
                return;
            }

            await Controller.PreviewOsdAsync(displayMode, durationMs, backgroundOpacityPercent, sizePercent, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            if (ReferenceEquals(_osdPreviewDebounceCts, cts))
            {
                _osdPreviewDebounceCts = null;
            }

            cts.Dispose();
        }
    }

    private void CancelPendingOsdPreview()
    {
        var cts = _osdPreviewDebounceCts;
        _osdPreviewDebounceCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        if (ThemeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string theme)
        {
            if (string.Equals(theme, Controller.ThemePreference, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Controller.ApplyThemePreference(theme);
        }
    }

    private async void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        if (LanguageComboBox.SelectedItem is not ComboBoxItem item || item.Tag is not string languagePreference)
        {
            return;
        }

        if (string.Equals(languagePreference, Controller.LanguagePreference, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Controller.SetLanguagePreference(languagePreference);
        await ShowLanguageRestartAsync();
    }

    private async void OnAutostartChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || AutostartToggleSwitch.IsOn == Controller.AutostartEnabled)
        {
            return;
        }

        var desired = AutostartToggleSwitch.IsOn;
        try
        {
            await Controller.SetAutostartEnabledAsync(desired);
        }
        catch (Exception exception)
        {
            SyncState();
            await ShowMessageAsync(
                ResourceStringService.GetString("Settings.Messages.AutostartFailed.Title", "Could not update startup setting"),
                exception.Message);
        }
    }

    private void OnOsdSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplyOsdSettingsFromControls();
    }

    private void OnOsdSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        ApplyOsdSettingsFromControls();
    }

    private void OnCapsLockOsdChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || CapsLockOsdToggleSwitch.IsOn == Controller.CapsLockOsdEnabled)
        {
            return;
        }

        Controller.SetCapsLockOsdEnabled(CapsLockOsdToggleSwitch.IsOn);
    }

    private void OnTrayQuickHubChanged(object sender, RoutedEventArgs e)
    {
        if (!_isLoading && TrayQuickHubToggleSwitch.IsOn != Controller.TrayQuickHubEnabled)
        {
            Controller.SetTrayQuickHubEnabled(TrayQuickHubToggleSwitch.IsOn);
        }
    }

    private void OnTrayIconChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || TrayIconToggleSwitch.IsOn == Controller.TrayIconEnabled)
        {
            return;
        }

        Controller.SetTrayIconEnabled(TrayIconToggleSwitch.IsOn);
    }

    private void OnShowEasterEggsChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || ShowEasterEggsToggleSwitch.IsOn == Controller.ShowEasterEggs)
        {
            return;
        }

        var show = ShowEasterEggsToggleSwitch.IsOn;
        SettingsRowCat.PlayToggleReveal(show);
        Controller.SetEasterEggsVisible(show);
    }

    private async void OnOpenGitHubClick(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(GitHubRepositoryUri);
    }

    private async void OnOpenBilibiliClick(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(BilibiliHomeUri);
    }

    private void OnOpenConfigFolderClick(object sender, RoutedEventArgs e)
    {
        Controller.OpenConfigFolder();
    }

    private async void OnRestoreDefaultsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            RequestedTheme = App.ThemeService.GetResolvedTheme(),
            XamlRoot = Content.XamlRoot,
            Title = ResourceStringService.GetString("Settings.Messages.RestoreDefaults.Title", "Restore defaults?"),
            Content = ResourceStringService.GetString("Settings.Messages.RestoreDefaults.Body", "This will replace the current configuration with the default settings."),
            PrimaryButtonText = ResourceStringService.GetString("Dialog.RestoreDefaults", "Restore defaults"),
            CloseButtonText = ResourceStringService.GetString("Dialog.Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            Controller.RestoreDefaults();
            SyncState();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync(
                ResourceStringService.GetString("Settings.Messages.RestoreDefaultsFailed.Title", "Could not restore defaults"),
                exception.Message);
        }
    }

    private static void SelectComboItem(ComboBox comboBox, string value)
    {
        foreach (var candidate in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(candidate.Tag as string, value, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = candidate;
                return;
            }
        }

        comboBox.SelectedIndex = 0;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            RequestedTheme = App.ThemeService.GetResolvedTheme(),
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = ResourceStringService.GetString("Dialog.Close", "Close")
        };

        await dialog.ShowAsync();
    }

    private async Task ShowLanguageRestartAsync()
    {
        var dialog = new ContentDialog
        {
            RequestedTheme = App.ThemeService.GetResolvedTheme(),
            XamlRoot = Content.XamlRoot,
            Title = ResourceStringService.GetString("Settings.Messages.LanguageRestart.Title", "Restart required"),
            Content = ResourceStringService.GetString("Settings.Messages.LanguageRestart.Body", "Language changes will apply after restarting Meow Box."),
            PrimaryButtonText = ResourceStringService.GetString("Dialog.RestartNow", "Restart now"),
            CloseButtonText = ResourceStringService.GetString("Dialog.Later", "Later"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            App.Restart();
        }
    }
}
