using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MeowBox.Controller.Services;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace MeowBox.Controller.Views;

public sealed partial class NfcPage : Page
{
    private const double CompactScenarioThresholdDip = 640d;
    private const double CompactFormThresholdDip = 520d;
    private const double CompactActionBarThresholdDip = 420d;

    private readonly ObservableCollection<NfcRecordDisplayItem> _recordItems = new();
    private CancellationTokenSource? _pageLifetimeCts;
    private NfcStatusSnapshot? _lastStatus;
    private NfcReadResult? _lastRead;
    private byte[]? _lastReadImage;
    private bool _isActive;
    private bool _isBusy;
    private string _selectedScenario = "Wifi";
    private string _selectedContactMode = "VCard";
    private string? _transientNoticeTitle;
    private string? _transientNoticeMessage;
    private InfoBarSeverity _transientNoticeSeverity = InfoBarSeverity.Informational;

    public MeowBoxController Controller => App.Controller;

    public NfcPage()
    {
        InitializeComponent();
        NfcRecordsList.ItemsSource = _recordItems;
        NfcWifiAuthComboBox.SelectedIndex = 0;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isActive = true;
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = new CancellationTokenSource();
        Controller.PropertyChanged += OnControllerPropertyChanged;
        ActualThemeChanged += OnActualThemeChanged;

        StartServiceFromNfcButton.Content = ResourceStringService.GetString("QuickService.Start", "Start service");
        UpdateResponsiveLayout(ActualWidth);
        SyncScenarioSelectionUi();
        SyncContactModeUi();
        SyncUiState();
        _ = RefreshStatusAsync(_pageLifetimeCts.Token, autoReadTagIfReady: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = null;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        SyncScenarioSelectionUi();
        SyncContactModeUi();
        SyncUiState();
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeowBoxController.ServiceRunning) or
            nameof(MeowBoxController.ServiceState) or
            nameof(MeowBoxController.WorkerElevated))
        {
            if (_isActive)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    SyncUiState();
                    if (_pageLifetimeCts is not null && !_isBusy)
                    {
                        _ = RefreshStatusAsync(_pageLifetimeCts.Token, autoReadTagIfReady: _lastRead is null);
                    }
                });
            }
        }
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        // 4 scenario cards: 4x1 on wide windows, 2x2 on narrow windows.
        var compactScenarios = width < CompactScenarioThresholdDip;
        if (compactScenarios)
        {
            NfcScenarioGrid.ColumnDefinitions[2].Width = new GridLength(0);
            NfcScenarioGrid.ColumnDefinitions[3].Width = new GridLength(0);
            Grid.SetRow(ScenarioWifiButton, 0);
            Grid.SetColumn(ScenarioWifiButton, 0);
            Grid.SetRow(ScenarioUrlButton, 0);
            Grid.SetColumn(ScenarioUrlButton, 1);
            Grid.SetRow(ScenarioContactButton, 1);
            Grid.SetColumn(ScenarioContactButton, 0);
            Grid.SetRow(ScenarioNoteButton, 1);
            Grid.SetColumn(ScenarioNoteButton, 1);
        }
        else
        {
            NfcScenarioGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            NfcScenarioGrid.ColumnDefinitions[3].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ScenarioWifiButton, 0);
            Grid.SetColumn(ScenarioWifiButton, 0);
            Grid.SetRow(ScenarioUrlButton, 0);
            Grid.SetColumn(ScenarioUrlButton, 1);
            Grid.SetRow(ScenarioContactButton, 0);
            Grid.SetColumn(ScenarioContactButton, 2);
            Grid.SetRow(ScenarioNoteButton, 0);
            Grid.SetColumn(ScenarioNoteButton, 3);
        }

        // Form fields & advanced diagnostics stack cleanly on narrow windows.
        var compactForms = width < CompactFormThresholdDip;
        if (compactForms)
        {
            WifiFormTopGrid.ColumnDefinitions[1].Width = new GridLength(0);
            Grid.SetRow(WifiAuthField, 1);
            Grid.SetColumn(WifiAuthField, 0);

            ContactVCardGrid.ColumnDefinitions[1].Width = new GridLength(0);
            Grid.SetRow(ContactNameField, 0);
            Grid.SetColumn(ContactNameField, 0);
            Grid.SetRow(ContactPhoneField, 1);
            Grid.SetColumn(ContactPhoneField, 0);
            Grid.SetRow(ContactEmailField, 2);
            Grid.SetColumn(ContactEmailField, 0);
            Grid.SetRow(ContactWebsiteField, 3);
            Grid.SetColumn(ContactWebsiteField, 0);

            NfcHardwareMetricsGrid.ColumnDefinitions[1].Width = new GridLength(0);
            NfcHardwareMetricsGrid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetRow(NfcHardwareCell, 0);
            Grid.SetColumn(NfcHardwareCell, 0);
            Grid.SetRow(NfcDriverCell, 1);
            Grid.SetColumn(NfcDriverCell, 0);
            Grid.SetRow(NfcMappingCell, 2);
            Grid.SetColumn(NfcMappingCell, 0);

            Grid.SetRow(OpenNfcBackupFolderButton, 1);
            Grid.SetColumn(OpenNfcBackupFolderButton, 0);
        }
        else
        {
            WifiFormTopGrid.ColumnDefinitions[1].Width = new GridLength(180);
            Grid.SetRow(WifiAuthField, 0);
            Grid.SetColumn(WifiAuthField, 1);

            ContactVCardGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ContactNameField, 0);
            Grid.SetColumn(ContactNameField, 0);
            Grid.SetRow(ContactPhoneField, 0);
            Grid.SetColumn(ContactPhoneField, 1);
            Grid.SetRow(ContactEmailField, 1);
            Grid.SetColumn(ContactEmailField, 0);
            Grid.SetRow(ContactWebsiteField, 1);
            Grid.SetColumn(ContactWebsiteField, 1);

            NfcHardwareMetricsGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            NfcHardwareMetricsGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(NfcHardwareCell, 0);
            Grid.SetColumn(NfcHardwareCell, 0);
            Grid.SetRow(NfcDriverCell, 0);
            Grid.SetColumn(NfcDriverCell, 1);
            Grid.SetRow(NfcMappingCell, 0);
            Grid.SetColumn(NfcMappingCell, 2);

            Grid.SetRow(OpenNfcBackupFolderButton, 0);
            Grid.SetColumn(OpenNfcBackupFolderButton, 2);
        }

        var compactActions = width < CompactActionBarThresholdDip;
        Grid.SetRow(RestoreFactoryNfcButton, compactActions ? 1 : 0);
        Grid.SetColumn(RestoreFactoryNfcButton, compactActions ? 0 : 1);
    }

    private async Task RefreshStatusAsync(CancellationToken cancellationToken, bool autoReadTagIfReady)
    {
        if (_isBusy)
        {
            return;
        }

        _isBusy = true;
        SyncUiState();
        try
        {
            var status = await Controller.GetNfcStatusAsync(cancellationToken);
            if (!_isActive || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            _lastStatus = status;

            if (autoReadTagIfReady && CanAccessHardware())
            {
                try
                {
                    var readResult = await Controller.ReadNfcTagAsync(cancellationToken);
                    if (_isActive && !cancellationToken.IsCancellationRequested)
                    {
                        ApplyReadResult(readResult);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                    // Silent best-effort auto-read; user can explicitly click Read tag for detailed errors.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (_isActive)
            {
                SetTransientNotice(
                    ResourceStringService.GetString("Nfc.Status.ErrorTitle", "NFC status check failed"),
                    exception.Message,
                    InfoBarSeverity.Warning);
            }
        }
        finally
        {
            _isBusy = false;
            if (_isActive)
            {
                SyncUiState();
            }
        }
    }

    private async void OnStartServiceClick(object sender, RoutedEventArgs e)
    {
        ClearTransientNotice();
        StartServiceFromNfcButton.IsEnabled = false;
        try
        {
            await Controller.StartWorkerServiceAsync();
        }
        finally
        {
            if (_isActive && _pageLifetimeCts is not null)
            {
                await RefreshStatusAsync(_pageLifetimeCts.Token, autoReadTagIfReady: true);
            }
        }
    }

    private async void OnReadTagClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        ClearTransientNotice();
        _isBusy = true;
        SyncUiState();
        try
        {
            var token = _pageLifetimeCts?.Token ?? CancellationToken.None;
            _lastStatus = await Controller.GetNfcStatusAsync(token);
            if (!_isActive)
            {
                return;
            }

            if (!CanAccessHardware())
            {
                return;
            }

            var result = await Controller.ReadNfcTagAsync(token);
            if (!_isActive)
            {
                return;
            }

            ApplyReadResult(result);
            SetTransientNotice(
                ResourceStringService.GetString("Nfc.Message.ReadSuccess.Title", "Tag read complete"),
                string.Format(
                    CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Nfc.Message.ReadSuccess.Body", "Read {0} bytes ({1} used) from user EEPROM 0x0000-0x01FE."),
                    result.TotalBytes,
                    result.UsedBytes),
                InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (_isActive)
            {
                SetTransientNotice(
                    ResourceStringService.GetString("Nfc.Error.ReadFailed", "Could not read the NFC tag."),
                    exception.Message,
                    InfoBarSeverity.Error);
            }
        }
        finally
        {
            _isBusy = false;
            if (_isActive)
            {
                SyncUiState();
            }
        }
    }

    private void OnScenarioTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && !string.Equals(_selectedScenario, tag, StringComparison.Ordinal))
        {
            _selectedScenario = tag;
            SyncScenarioSelectionUi();
            UpdatePreviewAndWriteState();
        }
    }

    private void OnWifiAuthSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var isOpen = GetSelectedWifiAuth() == NfcWifiAuthType.Open;
        WifiPasswordField.Visibility = isOpen ? Visibility.Collapsed : Visibility.Visible;
        UpdatePreviewAndWriteState();
    }

    private void OnUrlPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string prefix })
        {
            NfcUrlTextBox.Text = prefix;
            NfcUrlTextBox.SelectionStart = prefix.Length;
            NfcUrlTextBox.Focus(FocusState.Programmatic);
            UpdatePreviewAndWriteState();
        }
    }

    private void OnContactModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode } && !string.Equals(_selectedContactMode, mode, StringComparison.Ordinal))
        {
            _selectedContactMode = mode;
            SyncContactModeUi();
            UpdatePreviewAndWriteState();
        }
    }

    private void OnNoteTemplateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string templateKey })
        {
            return;
        }

        var sample = templateKey switch
        {
            "Lost" => ResourceStringService.GetString(
                "Nfc.Note.TemplateLost",
                "If found, please contact: "),
            _ => ResourceStringService.GetString(
                "Nfc.Note.TemplateDevice",
                "Device note: ")
        };

        NfcNoteTextBox.Text = sample;
        NfcNoteTextBox.SelectionStart = sample.Length;
        NfcNoteTextBox.Focus(FocusState.Programmatic);
        UpdatePreviewAndWriteState();
    }

    private void OnFormInputChanged(object sender, RoutedEventArgs e)
    {
        UpdatePreviewAndWriteState();
    }

    private async void OnWriteTagClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !CanAccessHardware())
        {
            return;
        }

        var draft = EvaluateCurrentDraft();
        if (!draft.IsValid)
        {
            return;
        }

        var confirmBody = string.Format(
            CultureInfo.CurrentCulture,
            ResourceStringService.GetString(
                "Nfc.Confirm.WriteScenario.Body",
                "Content to write: {0}\n\nMeow Box backs up the current tag automatically before writing (preserving factory default data on your first write) and verifies the tag after writing."),
            draft.ConfirmSummary);

        var confirmed = await ConfirmActionAsync(
            ResourceStringService.GetString("Nfc.Confirm.Write.Title", "Write to built-in NFC tag?"),
            confirmBody,
            ResourceStringService.GetString("Nfc.Confirm.Write.Primary", "Back up & write"));
        if (!confirmed || !_isActive)
        {
            return;
        }

        ClearTransientNotice();
        _isBusy = true;
        SyncUiState();
        try
        {
            var token = _pageLifetimeCts?.Token ?? CancellationToken.None;
            NfcWriteResult writeResult;

            if (draft.UseBinaryImageWrite)
            {
                if (_lastReadImage is null)
                {
                    var current = await Controller.ReadNfcTagAsync(token);
                    if (!_isActive)
                    {
                        return;
                    }

                    ApplyReadResult(current);
                }

                var targetImage = draft.BuildImage!(_lastReadImage);
                writeResult = await Controller.RestoreNfcImageAsync(targetImage, token);
            }
            else
            {
                writeResult = await Controller.WriteNfcNdefAsync(
                    draft.NdefKind,
                    draft.NdefContent,
                    GetDefaultLanguageCode(),
                    token);
            }

            if (!_isActive)
            {
                return;
            }

            if (writeResult.ReadBack is not null)
            {
                ApplyReadResult(writeResult.ReadBack);
            }

            SetTransientNotice(
                ResourceStringService.GetString("Nfc.Message.WriteSuccess.Title", "Tag updated and verified"),
                string.Format(
                    CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Nfc.Message.WriteSuccess.Body", "Updated {0} block(s), passed full 2044-byte read-back verification, and saved a backup."),
                    writeResult.BlocksWritten),
                InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (_isActive)
            {
                SetTransientNotice(
                    ResourceStringService.GetString("Nfc.Error.WriteFailed", "Could not write to the NFC tag."),
                    exception.Message,
                    InfoBarSeverity.Error);
            }
        }
        finally
        {
            _isBusy = false;
            if (_isActive)
            {
                SyncUiState();
            }
        }
    }

    private async void OnExportImageClick(object sender, RoutedEventArgs e)
    {
        if (_lastReadImage is null || _lastReadImage.Length != Ntag5Memory.UserByteCount || App.MainWindow is null)
        {
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"ntag5-backup-{DateTime.Now:yyyyMMdd-HHmmss}"
        };
        picker.FileTypeChoices.Add("NTAG5 Binary Image", new List<string> { ".bin" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));

        var file = await picker.PickSaveFileAsync();
        if (file is null || !_isActive)
        {
            return;
        }

        await File.WriteAllBytesAsync(file.Path, _lastReadImage);
        SetTransientNotice(
            ResourceStringService.GetString("Nfc.Message.ExportSuccess.Title", "Image exported"),
            file.Path,
            InfoBarSeverity.Success);
        SyncUiState();
    }

    private async void OnImportImageClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !CanAccessHardware() || App.MainWindow is null)
        {
            return;
        }

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".bin");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));

        var file = await picker.PickSingleFileAsync();
        if (file is null || !_isActive)
        {
            return;
        }

        byte[] image;
        try
        {
            image = await File.ReadAllBytesAsync(file.Path);
            Ntag5Memory.ValidateImage(image);
        }
        catch (Exception exception)
        {
            SetTransientNotice(
                ResourceStringService.GetString("Nfc.Error.InvalidImage", "Invalid 2044-byte NFC image"),
                exception.Message,
                InfoBarSeverity.Error);
            SyncUiState();
            return;
        }

        var confirmed = await ConfirmActionAsync(
            ResourceStringService.GetString("Nfc.Confirm.Restore.Title", "Restore 2044-byte image to NFC tag?"),
            string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("Nfc.Confirm.Restore.Body", "This will back up the current tag, write changed blocks from {0} (SHA-256: {1}), and verify read-back."),
                file.Name,
                Ntag5Memory.Sha256(image)[..12]),
            ResourceStringService.GetString("Nfc.Confirm.Restore.Primary", "Restore image"));
        if (!confirmed || !_isActive)
        {
            return;
        }

        await RunRestoreAsync(() => Controller.RestoreNfcImageAsync(image, _pageLifetimeCts?.Token ?? CancellationToken.None));
    }

    private async void OnRestoreFactoryClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !CanAccessHardware())
        {
            return;
        }

        if (!HasFactoryBackup())
        {
            SetTransientNotice(
                ResourceStringService.GetString("Nfc.RestoreFactory.AlreadyDefaultTitle", "Restore factory settings"),
                ResourceStringService.GetString(
                    "Nfc.RestoreFactory.AlreadyDefaultBody",
                    "The tag already contains factory default data. After your first custom write, you can restore factory settings here."),
                InfoBarSeverity.Informational);
            SyncUiState();
            return;
        }

        var confirmed = await ConfirmActionAsync(
            ResourceStringService.GetString("Nfc.Confirm.RestoreFactory.Title", "Restore factory settings?"),
            ResourceStringService.GetString(
                "Nfc.Confirm.RestoreFactory.Body",
                "This restores the original factory default data saved before your first custom write and verifies the tag."),
            ResourceStringService.GetString("Nfc.Confirm.RestoreFactory.Primary", "Restore factory settings"));
        if (!confirmed || !_isActive)
        {
            return;
        }

        await RunRestoreAsync(() => Controller.RestoreNfcFactoryBackupAsync(_pageLifetimeCts?.Token ?? CancellationToken.None));
    }

    private async Task RunRestoreAsync(Func<Task<NfcWriteResult>> restoreAction)
    {
        ClearTransientNotice();
        _isBusy = true;
        SyncUiState();
        try
        {
            var result = await restoreAction();
            if (!_isActive)
            {
                return;
            }

            if (result.ReadBack is not null)
            {
                ApplyReadResult(result.ReadBack);
            }

            SetTransientNotice(
                ResourceStringService.GetString("Nfc.Message.RestoreSuccess.Title", "Tag image restored and verified"),
                string.Format(
                    CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Nfc.Message.WriteSuccess.Body", "Updated {0} block(s), passed full 2044-byte read-back verification, and saved a backup."),
                    result.BlocksWritten),
                InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (_isActive)
            {
                SetTransientNotice(
                    ResourceStringService.GetString("Nfc.Error.RestoreFailed", "Could not restore the NFC tag image."),
                    exception.Message,
                    InfoBarSeverity.Error);
            }
        }
        finally
        {
            _isBusy = false;
            if (_isActive)
            {
                SyncUiState();
            }
        }
    }

    private void OnOpenBackupFolderClick(object sender, RoutedEventArgs e)
    {
        var dir = !string.IsNullOrWhiteSpace(_lastStatus?.BackupDirectory)
            ? _lastStatus.BackupDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeowBox", "nfc-backups");
        Controller.OpenFolder(dir);
    }

    private void ApplyReadResult(NfcReadResult result)
    {
        _lastRead = result;
        _lastReadImage = string.IsNullOrWhiteSpace(result.ImageBase64)
            ? null
            : Convert.FromBase64String(result.ImageBase64);

        if (_lastStatus is not null)
        {
            _lastStatus.HasFactoryBackup = result.HasFactoryBackup;
            _lastStatus.BackupCount = result.BackupCount;
            if (result.HasRuntimeStatus)
            {
                _lastStatus.HasRuntimeStatus = true;
                _lastStatus.Config1Register = result.Config1Register;
                _lastStatus.IsSramMirrorActive = result.IsSramMirrorActive;
            }
        }

        _recordItems.Clear();
        foreach (var record in result.Records)
        {
            var kindLabel = record.Kind switch
            {
                NfcRecordKind.Text => ResourceStringService.GetString("Nfc.RecordKind.Text", "Text"),
                NfcRecordKind.Uri => ResourceStringService.GetString("Nfc.RecordKind.Uri", "URL"),
                NfcRecordKind.Wifi => ResourceStringService.GetString("Nfc.RecordKind.Wifi", "Wi-Fi"),
                NfcRecordKind.VCard => ResourceStringService.GetString("Nfc.RecordKind.VCard", "vCard"),
                _ => ResourceStringService.GetString("Nfc.RecordKind.Other", "Data")
            };
            var typeSummary = string.IsNullOrWhiteSpace(record.Language)
                ? $"TNF={record.Tnf} · {record.Type}"
                : $"TNF={record.Tnf} · {record.Type} ({record.Language})";
            var showHex = string.Equals(record.Kind, NfcRecordKind.Other, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(record.PreviewHex);

            var primaryValue = string.Equals(record.Kind, NfcRecordKind.Wifi, StringComparison.OrdinalIgnoreCase)
                ? FormatWifiRawRecordDisplay(record)
                : string.IsNullOrWhiteSpace(record.Value)
                    ? record.PreviewHex
                    : record.Value;

            _recordItems.Add(new NfcRecordDisplayItem(
                kindLabel,
                typeSummary,
                string.Format(CultureInfo.CurrentCulture, "{0} B", record.PayloadLength),
                primaryValue,
                record.PreviewHex,
                showHex ? Visibility.Visible : Visibility.Collapsed));
        }
    }

    private void SyncUiState()
    {
        var unknown = ResourceStringService.GetString("Battery.Overview.Unknown", "--");
        var status = _lastStatus;

        // Advanced hardware diagnostics
        NfcHardwareValueText.Text = status is null
            ? unknown
            : status.HardwarePresent
                ? ResourceStringService.GetString("Nfc.Status.Detected", "Detected")
                : ResourceStringService.GetString("Nfc.Status.NotDetected", "Not detected");

        NfcDriverValueText.Text = status is null
            ? unknown
            : status.DriverRunning
                ? ResourceStringService.GetString("Nfc.Status.Running", "Running")
                : ResourceStringService.GetString("Nfc.Status.NotRunning", "Not running");

        if (status is { HasRuntimeStatus: true })
        {
            NfcMappingValueText.Text = status.IsSramMirrorActive
                ? ResourceStringService.GetString("Nfc.Mapping.SramMirror", "SRAM mirror + EEPROM")
                : ResourceStringService.GetString("Nfc.Mapping.EepromOnly", "EEPROM (0x0000-0x01FE)");
        }
        else
        {
            NfcMappingValueText.Text = unknown;
        }

        // Top InfoBar priority: service stopped -> hardware/driver missing -> transient notice
        var showStartAction = false;
        if (!Controller.ServiceRunning)
        {
            NfcNoticeInfoBar.Title = ResourceStringService.GetString("Battery.Runtime.NotRunning", "Background service is not running.");
            NfcNoticeInfoBar.Message = ResourceStringService.GetString("Nfc.Notice.StartService", "Start the elevated background service to read or update the built-in NFC tag.");
            NfcNoticeInfoBar.Severity = InfoBarSeverity.Informational;
            NfcNoticeInfoBar.Visibility = Visibility.Visible;
            NfcNoticeInfoBar.IsOpen = true;
            showStartAction = Controller.ServiceState is not WorkerServiceState.Starting and not WorkerServiceState.Stopping;
        }
        else if (status is { HardwarePresent: false } or { DriverRunning: false })
        {
            NfcNoticeInfoBar.Title = ResourceStringService.GetString("Nfc.Notice.UnavailableTitle", "Built-in NFC hardware or driver unavailable");
            NfcNoticeInfoBar.Message = ResourceStringService.GetString("Nfc.Notice.UnavailableBody", "ACPI\\NTAG5332 or the OEM NTAG5Driver service was not found. Meow Box does not bundle or replace OEM NFC drivers.");
            NfcNoticeInfoBar.Severity = InfoBarSeverity.Warning;
            NfcNoticeInfoBar.Visibility = Visibility.Visible;
            NfcNoticeInfoBar.IsOpen = true;
        }
        else if (!string.IsNullOrWhiteSpace(_transientNoticeTitle))
        {
            NfcNoticeInfoBar.Title = _transientNoticeTitle;
            NfcNoticeInfoBar.Message = _transientNoticeMessage ?? string.Empty;
            NfcNoticeInfoBar.Severity = _transientNoticeSeverity;
            NfcNoticeInfoBar.Visibility = Visibility.Visible;
            NfcNoticeInfoBar.IsOpen = true;
        }
        else
        {
            NfcNoticeInfoBar.IsOpen = false;
            NfcNoticeInfoBar.Visibility = Visibility.Collapsed;
        }

        StartServiceFromNfcButton.Visibility = showStartAction ? Visibility.Visible : Visibility.Collapsed;
        StartServiceFromNfcButton.IsEnabled = showStartAction;

        // Hero plain-language status card
        SyncHeroCard();

        // Advanced raw read metrics & records
        if (_lastRead is not null)
        {
            NfcAdvancedRawSection.Visibility = Visibility.Visible;
            NfcReadMetricsPanel.Visibility = Visibility.Visible;
            NfcUsedBytesValueText.Text = string.Format(CultureInfo.CurrentCulture, "{0} / {1} B", _lastRead.UsedBytes, _lastRead.TotalBytes);
            NfcSha256ValueText.Text = _lastRead.Sha256;
            ToolTipService.SetToolTip(NfcSha256ValueText, _lastRead.Sha256);
            NfcRecordsList.Visibility = _recordItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            NfcAdvancedRawSection.Visibility = Visibility.Collapsed;
            NfcReadMetricsPanel.Visibility = Visibility.Collapsed;
            NfcRecordsList.Visibility = Visibility.Collapsed;
        }

        var canAccess = CanAccessHardware() && !_isBusy;
        ReadNfcButton.IsEnabled = !_isBusy && Controller.ServiceRunning;
        ExportNfcImageButton.IsEnabled = !_isBusy && _lastReadImage is { Length: Ntag5Memory.UserByteCount };
        ImportNfcImageButton.IsEnabled = canAccess;
        RestoreFactoryNfcButton.IsEnabled = canAccess;

        // Backup status in Advanced expander & Hero assurance strip
        var hasFactory = HasFactoryBackup();
        var backupCount = _lastRead?.BackupCount ?? _lastStatus?.BackupCount ?? 0;
        NfcBackupStatusText.Text = hasFactory
            ? string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("Nfc.Backup.StatusWithFactory", "Factory default backup is preserved ({0} backup file(s) saved locally)."),
                backupCount)
            : ResourceStringService.GetString("Nfc.Backup.StatusNoFactory", "No backup created yet. Your first write automatically preserves factory default data.");

        NfcAssuranceIcon.Glyph = hasFactory ? "\uE73E" : "\uE83D";
        NfcAssuranceText.Text = hasFactory
            ? ResourceStringService.GetString("Nfc.Assurance.HasBackup", "Factory default backup is preserved and can be restored at any time.")
            : ResourceStringService.GetString("Nfc.Assurance.AutoBackup", "Factory default data is backed up automatically before your first write and can be restored at any time.");

        UpdatePreviewAndWriteState();
    }

    private void SyncHeroCard()
    {
        NfcStatusPill.Visibility = Visibility.Collapsed;
        NfcHeroDetailBorder.Visibility = Visibility.Collapsed;
        NfcHeroDetailSecondaryText.Visibility = Visibility.Collapsed;

        var status = _lastStatus;
        if (!Controller.ServiceRunning)
        {
            NfcHeroIcon.Glyph = "\uE7BA";
            NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.ServiceStopped.Title", "Background service not running");
            NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.ServiceStopped.Body", "Start the background service above to read or write the built-in NFC tag.");
            return;
        }

        if (status is { HardwarePresent: false } or { DriverRunning: false })
        {
            NfcHeroIcon.Glyph = "\uE7BA";
            NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.Unavailable.Title", "Built-in NFC unavailable");
            NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.Unavailable.Body", "NTAG5 hardware or the OEM driver was not detected on this device.");
            return;
        }

        if (_lastRead is null)
        {
            NfcHeroIcon.Glyph = "\uE8EC";
            NfcHeroTitleText.Text = _isBusy
                ? ResourceStringService.GetString("Nfc.Hero.Reading.Title", "Reading tag...")
                : ResourceStringService.GetString("Nfc.Hero.NotRead.Title", "Built-in NFC tag");
            NfcHeroDescriptionText.Text = _isBusy
                ? ResourceStringService.GetString("Nfc.Hero.Reading.Body", "Reading current content from the touchpad NFC tag.")
                : ResourceStringService.GetString("Nfc.Hero.NotRead.Body", "Select \"Read tag\" to inspect what is currently stored on the touchpad NFC tag.");
            return;
        }

        var scenario = _lastReadImage is { Length: Ntag5Memory.UserByteCount }
            ? NdefCodec.DetectScenario(_lastReadImage)
            : NdefCodec.DetectScenario(_lastRead.Records);

        switch (scenario.Kind)
        {
            case NfcTagScenarioKind.XiaomiShare:
                NfcHeroIcon.Glyph = "\uE8EA";
                ShowStatusPill(ResourceStringService.GetString("Nfc.Pill.FactoryDefault", "Factory default"));
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.XiaomiShare.Title", "Xiaomi Share");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.XiaomiShare.Body", "Tap a Xiaomi phone on the touchpad to trigger Xiaomi Share.");
                break;

            case NfcTagScenarioKind.Wifi:
                NfcHeroIcon.Glyph = "\uE701";
                ShowStatusPill(ResourceStringService.GetString("Nfc.Pill.Custom", "Custom"));
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.Wifi.Title", "Wi-Fi network");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.Wifi.Body", "Tap a phone on the touchpad to prompt connecting to this Wi-Fi network.");
                var authLabel = FormatWifiAuthLabel(scenario.WifiConfig?.AuthType ?? NfcWifiAuthType.Wpa2Wpa3);
                var pwdSummary = string.IsNullOrEmpty(scenario.SecondaryDetail)
                    ? ResourceStringService.GetString("Nfc.Wifi.NoPassword", "No password")
                    : ResourceStringService.GetString("Nfc.Wifi.PasswordMasked", "Password: ••••••••");
                ShowHeroDetail(scenario.PrimaryDetail, $"{authLabel} · {pwdSummary}");
                break;

            case NfcTagScenarioKind.WebUrl:
                NfcHeroIcon.Glyph = "\uE774";
                ShowStatusPill(ResourceStringService.GetString("Nfc.Pill.Custom", "Custom"));
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.WebUrl.Title", "Website");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.WebUrl.Body", "Tap a phone on the touchpad to open this link in a browser.");
                ShowHeroDetail(scenario.PrimaryDetail, null);
                break;

            case NfcTagScenarioKind.ContactCard:
                NfcHeroIcon.Glyph = "\uE77B";
                ShowStatusPill(ResourceStringService.GetString("Nfc.Pill.Custom", "Custom"));
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.ContactCard.Title", "Contact card");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.ContactCard.Body", "Tap a phone on the touchpad to save this contact.");
                ShowHeroDetail(scenario.PrimaryDetail, scenario.SecondaryDetail);
                break;

            case NfcTagScenarioKind.PhoneCall:
                NfcHeroIcon.Glyph = "\uE717";
                ShowStatusPill(ResourceStringService.GetString("Nfc.Pill.Custom", "Custom"));
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.Phone.Title", "Phone number");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.Phone.Body", "Tap a phone on the touchpad to dial this number.");
                ShowHeroDetail(scenario.PrimaryDetail, null);
                break;

            case NfcTagScenarioKind.Email:
                NfcHeroIcon.Glyph = "\uE715";
                ShowStatusPill(ResourceStringService.GetString("Nfc.Pill.Custom", "Custom"));
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.Email.Title", "Email address");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.Email.Body", "Tap a phone on the touchpad to compose an email.");
                ShowHeroDetail(scenario.PrimaryDetail, null);
                break;

            case NfcTagScenarioKind.TextNote:
                NfcHeroIcon.Glyph = "\uE70B";
                ShowStatusPill(ResourceStringService.GetString("Nfc.Pill.Custom", "Custom"));
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.TextNote.Title", "Text");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.TextNote.Body", "Tap a phone on the touchpad to view this text.");
                ShowHeroDetail(TruncateSingleLine(scenario.PrimaryDetail, 180), null);
                break;

            case NfcTagScenarioKind.Empty:
                NfcHeroIcon.Glyph = "\uE8EC";
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.Empty.Title", "Empty tag");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.Empty.Body", "No readable NDEF content was found on the tag.");
                break;

            default:
                NfcHeroIcon.Glyph = "\uE8EC";
                NfcHeroTitleText.Text = ResourceStringService.GetString("Nfc.Hero.Custom.Title", "Custom data");
                NfcHeroDescriptionText.Text = ResourceStringService.GetString("Nfc.Hero.Custom.Body", "The tag contains vendor or non-standard data. Expand Advanced options below to inspect.");
                if (!string.IsNullOrWhiteSpace(scenario.PrimaryDetail))
                {
                    ShowHeroDetail(scenario.PrimaryDetail, null);
                }

                break;
        }
    }

    private void ShowStatusPill(string text)
    {
        NfcStatusPillText.Text = text;
        NfcStatusPill.Visibility = Visibility.Visible;
    }

    private void ShowHeroDetail(string primary, string? secondary)
    {
        if (string.IsNullOrWhiteSpace(primary))
        {
            return;
        }

        NfcHeroDetailPrimaryText.Text = primary;
        NfcHeroDetailBorder.Visibility = Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(secondary))
        {
            NfcHeroDetailSecondaryText.Text = secondary;
            NfcHeroDetailSecondaryText.Visibility = Visibility.Visible;
        }
    }

    private void SyncScenarioSelectionUi()
    {
        WifiFormPanel.Visibility = _selectedScenario == "Wifi" ? Visibility.Visible : Visibility.Collapsed;
        UrlFormPanel.Visibility = _selectedScenario == "Url" ? Visibility.Visible : Visibility.Collapsed;
        ContactFormPanel.Visibility = _selectedScenario == "Contact" ? Visibility.Visible : Visibility.Collapsed;
        NoteFormPanel.Visibility = _selectedScenario == "Note" ? Visibility.Visible : Visibility.Collapsed;

        ApplySelectableButtonStyle(ScenarioWifiButton, _selectedScenario == "Wifi");
        ApplySelectableButtonStyle(ScenarioUrlButton, _selectedScenario == "Url");
        ApplySelectableButtonStyle(ScenarioContactButton, _selectedScenario == "Contact");
        ApplySelectableButtonStyle(ScenarioNoteButton, _selectedScenario == "Note");
    }

    private void SyncContactModeUi()
    {
        ContactVCardGrid.Visibility = _selectedContactMode == "VCard" ? Visibility.Visible : Visibility.Collapsed;
        ContactTelPanel.Visibility = _selectedContactMode == "Tel" ? Visibility.Visible : Visibility.Collapsed;
        ContactMailPanel.Visibility = _selectedContactMode == "Mailto" ? Visibility.Visible : Visibility.Collapsed;

        ApplySelectableButtonStyle(ContactModeVCardButton, _selectedContactMode == "VCard");
        ApplySelectableButtonStyle(ContactModeTelButton, _selectedContactMode == "Tel");
        ApplySelectableButtonStyle(ContactModeMailButton, _selectedContactMode == "Mailto");
    }

    private static void ApplySelectableButtonStyle(Button button, bool selected)
    {
        if (selected)
        {
            button.Background = Application.Current.Resources["AppPickerSelectedBackgroundBrush"] as Brush;
            button.BorderBrush = Application.Current.Resources["AppPickerSelectedBorderBrush"] as Brush;
            button.BorderThickness = new Thickness(1.5);
        }
        else
        {
            button.ClearValue(Button.BackgroundProperty);
            button.ClearValue(Button.BorderBrushProperty);
            button.BorderThickness = new Thickness(1);
        }
    }

    private void UpdatePreviewAndWriteState()
    {
        var draft = EvaluateCurrentDraft();
        NfcLivePreviewText.Text = draft.PreviewText;
        NfcWriteByteCountText.Text = string.Format(
            CultureInfo.CurrentCulture,
            "{0} / {1} B",
            draft.EstimatedBytes,
            Ntag5Memory.UserByteCount);

        if (draft.EstimatedBytes > Ntag5Memory.UserByteCount || draft.HasLimitError)
        {
            NfcWriteByteCountText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 224, 92, 92));
        }
        else
        {
            NfcWriteByteCountText.ClearValue(TextBlock.ForegroundProperty);
        }

        WriteNfcButton.IsEnabled = CanAccessHardware() && !_isBusy && draft.IsValid;
    }

    private NfcWriteDraft EvaluateCurrentDraft()
    {
        switch (_selectedScenario)
        {
            case "Wifi":
            {
                var ssid = NfcWifiSsidTextBox.Text?.Trim() ?? string.Empty;
                var auth = GetSelectedWifiAuth();
                var password = auth == NfcWifiAuthType.Open ? string.Empty : (NfcWifiPasswordBox.Password ?? string.Empty);
                var config = new NfcWifiConfig(ssid, password, auth);
                var bytes = NdefCodec.MeasureEncodedType5WifiSize(config, _lastReadImage);

                var ssidByteCount = Encoding.UTF8.GetByteCount(ssid);
                var pwdByteCount = Encoding.UTF8.GetByteCount(password);
                var limitError = ssidByteCount > 32 || pwdByteCount > 64 || bytes > Ntag5Memory.UserByteCount;

                if (string.IsNullOrEmpty(ssid))
                {
                    return new NfcWriteDraft(
                        false,
                        bytes,
                        limitError,
                        ResourceStringService.GetString("Nfc.Preview.WifiEmpty", "Enter a network name to preview the Wi-Fi prompt."),
                        string.Empty,
                        true,
                        NfcRecordKind.Wifi,
                        string.Empty,
                        null);
                }

                if (ssidByteCount > 32)
                {
                    return new NfcWriteDraft(
                        false,
                        bytes,
                        true,
                        ResourceStringService.GetString("Nfc.Validation.WifiSsidTooLong", "Wi-Fi network name cannot exceed 32 bytes."),
                        string.Empty,
                        true,
                        NfcRecordKind.Wifi,
                        string.Empty,
                        null);
                }

                if (auth != NfcWifiAuthType.Open && string.IsNullOrEmpty(password))
                {
                    return new NfcWriteDraft(
                        false,
                        bytes,
                        false,
                        ResourceStringService.GetString("Nfc.Validation.WifiPasswordRequired", "Enter a Wi-Fi password, or switch security to None (Open)."),
                        string.Empty,
                        true,
                        NfcRecordKind.Wifi,
                        string.Empty,
                        null);
                }

                if (pwdByteCount > 64)
                {
                    return new NfcWriteDraft(
                        false,
                        bytes,
                        true,
                        ResourceStringService.GetString("Nfc.Validation.WifiPasswordTooLong", "Wi-Fi password cannot exceed 64 bytes."),
                        string.Empty,
                        true,
                        NfcRecordKind.Wifi,
                        string.Empty,
                        null);
                }

                var preview = string.Format(
                    CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Nfc.Preview.WifiFormat", "Tapping a phone prompts to join \"{0}\"."),
                    ssid);
                var summary = string.Format(
                    CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Nfc.Confirm.SummaryWifi", "Wi-Fi ({0})"),
                    ssid);

                return new NfcWriteDraft(
                    bytes <= Ntag5Memory.UserByteCount,
                    bytes,
                    bytes > Ntag5Memory.UserByteCount,
                    preview,
                    summary,
                    true,
                    NfcRecordKind.Wifi,
                    string.Empty,
                    existing => NdefCodec.EncodeType5WifiImage(config, existing));
            }

            case "Url":
            {
                var normalized = NdefCodec.NormalizeWebUrl(NfcUrlTextBox.Text);
                var bytes = NdefCodec.MeasureEncodedType5Size(NfcRecordKind.Uri, normalized, GetDefaultLanguageCode(), _lastReadImage);
                if (string.IsNullOrEmpty(normalized))
                {
                    return new NfcWriteDraft(
                        false,
                        bytes,
                        false,
                        ResourceStringService.GetString("Nfc.Preview.UrlEmpty", "Enter a web address to preview the browser link."),
                        string.Empty,
                        false,
                        NfcRecordKind.Uri,
                        string.Empty,
                        null);
                }

                var preview = string.Format(
                    CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Nfc.Preview.UrlFormat", "Tapping a phone opens {0} in the browser."),
                    normalized);
                return new NfcWriteDraft(
                    bytes <= Ntag5Memory.UserByteCount,
                    bytes,
                    bytes > Ntag5Memory.UserByteCount,
                    preview,
                    normalized,
                    false,
                    NfcRecordKind.Uri,
                    normalized,
                    null);
            }

            case "Contact":
                return EvaluateContactDraft();

            default:
            {
                var text = NfcNoteTextBox.Text ?? string.Empty;
                var bytes = NdefCodec.MeasureEncodedType5Size(NfcRecordKind.Text, text, GetDefaultLanguageCode(), _lastReadImage);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return new NfcWriteDraft(
                        false,
                        bytes,
                        false,
                        ResourceStringService.GetString("Nfc.Preview.NoteEmpty", "Enter text to preview what displays when tapped."),
                        string.Empty,
                        false,
                        NfcRecordKind.Text,
                        string.Empty,
                        null);
                }

                var snippet = TruncateSingleLine(text.Trim(), 64);
                var preview = string.Format(
                    CultureInfo.CurrentCulture,
                    ResourceStringService.GetString("Nfc.Preview.NoteFormat", "Tapping a phone displays \"{0}\"."),
                    snippet);
                return new NfcWriteDraft(
                    bytes <= Ntag5Memory.UserByteCount,
                    bytes,
                    bytes > Ntag5Memory.UserByteCount,
                    preview,
                    snippet,
                    false,
                    NfcRecordKind.Text,
                    text,
                    null);
            }
        }
    }

    private NfcWriteDraft EvaluateContactDraft()
    {
        if (_selectedContactMode == "Tel")
        {
            var telUri = NdefCodec.NormalizeTelUri(NfcPhoneOnlyTextBox.Text);
            var bytes = NdefCodec.MeasureEncodedType5Size(NfcRecordKind.Uri, telUri, GetDefaultLanguageCode(), _lastReadImage);
            if (string.IsNullOrEmpty(telUri))
            {
                return new NfcWriteDraft(
                    false,
                    bytes,
                    false,
                    ResourceStringService.GetString("Nfc.Preview.PhoneEmpty", "Enter a phone number to preview the dial prompt."),
                    string.Empty,
                    false,
                    NfcRecordKind.Uri,
                    string.Empty,
                    null);
            }

            var phoneDisplay = telUri[4..];
            var preview = string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("Nfc.Preview.PhoneFormat", "Tapping a phone prompts to dial {0}."),
                phoneDisplay);
            return new NfcWriteDraft(
                bytes <= Ntag5Memory.UserByteCount,
                bytes,
                bytes > Ntag5Memory.UserByteCount,
                preview,
                phoneDisplay,
                false,
                NfcRecordKind.Uri,
                telUri,
                null);
        }

        if (_selectedContactMode == "Mailto")
        {
            var mailUri = NdefCodec.NormalizeMailtoUri(NfcEmailOnlyTextBox.Text);
            var bytes = NdefCodec.MeasureEncodedType5Size(NfcRecordKind.Uri, mailUri, GetDefaultLanguageCode(), _lastReadImage);
            if (string.IsNullOrEmpty(mailUri))
            {
                return new NfcWriteDraft(
                    false,
                    bytes,
                    false,
                    ResourceStringService.GetString("Nfc.Preview.EmailEmpty", "Enter an email address to preview the mail action."),
                    string.Empty,
                    false,
                    NfcRecordKind.Uri,
                    string.Empty,
                    null);
            }

            var emailDisplay = mailUri[7..];
            var preview = string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("Nfc.Preview.EmailFormat", "Tapping a phone opens mail to {0}."),
                emailDisplay);
            return new NfcWriteDraft(
                bytes <= Ntag5Memory.UserByteCount,
                bytes,
                bytes > Ntag5Memory.UserByteCount,
                preview,
                emailDisplay,
                false,
                NfcRecordKind.Uri,
                mailUri,
                null);
        }

        var contact = new NfcVCardContact(
            Name: NfcContactNameTextBox.Text?.Trim() ?? string.Empty,
            Phone: NfcContactPhoneTextBox.Text?.Trim() ?? string.Empty,
            Email: NfcContactEmailTextBox.Text?.Trim() ?? string.Empty,
            Website: NfcContactWebsiteTextBox.Text?.Trim() ?? string.Empty);

        var hasAny = !string.IsNullOrEmpty(contact.Name) ||
            !string.IsNullOrEmpty(contact.Phone) ||
            !string.IsNullOrEmpty(contact.Email) ||
            !string.IsNullOrEmpty(contact.Website);
        var vcardBytes = NdefCodec.MeasureEncodedType5VCardSize(contact, _lastReadImage);

        if (!hasAny)
        {
            return new NfcWriteDraft(
                false,
                vcardBytes,
                false,
                ResourceStringService.GetString("Nfc.Preview.ContactEmpty", "Enter at least one contact field to preview the contact card."),
                string.Empty,
                true,
                NfcRecordKind.VCard,
                string.Empty,
                null);
        }

        var displayName = !string.IsNullOrEmpty(contact.Name)
            ? contact.Name
            : !string.IsNullOrEmpty(contact.Phone)
                ? contact.Phone
                : !string.IsNullOrEmpty(contact.Email)
                    ? contact.Email
                    : contact.Website;

        var vcardPreview = string.Format(
            CultureInfo.CurrentCulture,
            ResourceStringService.GetString("Nfc.Preview.ContactFormat", "Tapping a phone prompts to save contact \"{0}\"."),
            displayName);
        var vcardSummary = string.Format(
            CultureInfo.CurrentCulture,
            ResourceStringService.GetString("Nfc.Confirm.SummaryContact", "Contact card ({0})"),
            displayName);

        return new NfcWriteDraft(
            vcardBytes <= Ntag5Memory.UserByteCount,
            vcardBytes,
            vcardBytes > Ntag5Memory.UserByteCount,
            vcardPreview,
            vcardSummary,
            true,
            NfcRecordKind.VCard,
            string.Empty,
            existing => NdefCodec.EncodeType5VCardImage(contact, existing));
    }

    private NfcWifiAuthType GetSelectedWifiAuth()
    {
        return ((NfcWifiAuthComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "Wpa" => NfcWifiAuthType.Wpa,
            "Wep" => NfcWifiAuthType.Wep,
            "Open" => NfcWifiAuthType.Open,
            _ => NfcWifiAuthType.Wpa2Wpa3
        };
    }

    private static string FormatWifiAuthLabel(NfcWifiAuthType authType)
    {
        return authType switch
        {
            NfcWifiAuthType.Wpa => "WPA",
            NfcWifiAuthType.Wep => "WEP",
            NfcWifiAuthType.Open => ResourceStringService.GetString("Nfc.Wifi.AuthOpen", "Open"),
            _ => "WPA / WPA2 / WPA3"
        };
    }

    private static string FormatWifiRawRecordDisplay(NfcParsedRecord record)
    {
        var auth = FormatWifiAuthLabel(record.WifiAuthType ?? (record.WifiHasPassword ? NfcWifiAuthType.Wpa2Wpa3 : NfcWifiAuthType.Open));
        var pwd = record.WifiHasPassword
            ? ResourceStringService.GetString("Nfc.Wifi.PasswordMasked", "Password: ••••••••")
            : ResourceStringService.GetString("Nfc.Wifi.NoPassword", "No password");
        return $"{record.Value} ({auth}, {pwd})";
    }

    private static string TruncateSingleLine(string value, int maxLength)
    {
        var single = value.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        return single.Length <= maxLength ? single : single[..maxLength] + "...";
    }

    private bool CanAccessHardware()
    {
        return Controller.ServiceRunning &&
            Controller.WorkerElevated &&
            _lastStatus is { HardwarePresent: true, DriverRunning: true };
    }

    private bool HasFactoryBackup()
    {
        return _lastRead?.HasFactoryBackup == true || _lastStatus?.HasFactoryBackup == true;
    }

    private static string GetDefaultLanguageCode()
    {
        return ResourceStringService.GetCurrentLanguageTag().StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "zh"
            : "en";
    }

    private void SetTransientNotice(string title, string message, InfoBarSeverity severity)
    {
        _transientNoticeTitle = title;
        _transientNoticeMessage = message;
        _transientNoticeSeverity = severity;
    }

    private void ClearTransientNotice()
    {
        _transientNoticeTitle = null;
        _transientNoticeMessage = null;
    }

    private async Task<bool> ConfirmActionAsync(string title, string body, string primaryButtonText)
    {
        var dialog = new ContentDialog
        {
            RequestedTheme = App.ThemeService.GetResolvedTheme(),
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = body,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = ResourceStringService.GetString("Dialog.Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private sealed record NfcWriteDraft(
        bool IsValid,
        int EstimatedBytes,
        bool HasLimitError,
        string PreviewText,
        string ConfirmSummary,
        bool UseBinaryImageWrite,
        string NdefKind,
        string NdefContent,
        Func<byte[]?, byte[]>? BuildImage);

    private sealed record NfcRecordDisplayItem(
        string KindLabel,
        string TypeSummary,
        string SizeLabel,
        string PrimaryValue,
        string HexPreview,
        Visibility HexPreviewVisibility);
}
