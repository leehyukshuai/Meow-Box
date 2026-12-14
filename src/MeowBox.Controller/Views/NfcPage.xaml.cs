using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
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
    private readonly ObservableCollection<NfcRecordDisplayItem> _recordItems = new();
    private CancellationTokenSource? _pageLifetimeCts;
    private NfcStatusSnapshot? _lastStatus;
    private NfcReadResult? _lastRead;
    private byte[]? _lastReadImage;
    private bool _isActive;
    private bool _isBusy;
    private string? _transientNoticeTitle;
    private string? _transientNoticeMessage;
    private InfoBarSeverity _transientNoticeSeverity = InfoBarSeverity.Informational;

    public MeowBoxController Controller => App.Controller;

    public NfcPage()
    {
        InitializeComponent();
        NfcRecordsList.ItemsSource = _recordItems;
        NfcWriteKindComboBox.SelectedIndex = 0;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isActive = true;
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = new CancellationTokenSource();
        Controller.PropertyChanged += OnControllerPropertyChanged;

        StartServiceFromNfcButton.Content = ResourceStringService.GetString("QuickService.Start", "Start service");
        UpdateWriteInputHints();
        SyncUiState();
        _ = RefreshStatusAsync(_pageLifetimeCts.Token);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = null;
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
                        _ = RefreshStatusAsync(_pageLifetimeCts.Token);
                    }
                });
            }
        }
    }

    private async Task RefreshStatusAsync(CancellationToken cancellationToken)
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

    private async void OnRefreshStatusClick(object sender, RoutedEventArgs e)
    {
        ClearTransientNotice();
        if (_pageLifetimeCts is not null)
        {
            await RefreshStatusAsync(_pageLifetimeCts.Token);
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
                await RefreshStatusAsync(_pageLifetimeCts.Token);
            }
        }
    }

    private async void OnReadTagClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !CanAccessHardware())
        {
            return;
        }

        ClearTransientNotice();
        _isBusy = true;
        SyncUiState();
        try
        {
            var token = _pageLifetimeCts?.Token ?? CancellationToken.None;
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

    private async void OnWriteTagClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !CanAccessHardware())
        {
            return;
        }

        var kind = GetSelectedWriteKind();
        var content = NfcWriteContentTextBox.Text ?? string.Empty;
        var trimmed = kind == NfcRecordKind.Uri ? content.Trim() : content;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        var estimatedBytes = NdefCodec.MeasureEncodedType5Size(kind, trimmed, GetDefaultLanguageCode(), _lastReadImage);
        if (estimatedBytes > Ntag5Memory.UserByteCount)
        {
            return;
        }

        var confirmed = await ConfirmActionAsync(
            ResourceStringService.GetString("Nfc.Confirm.Write.Title", "Write to built-in NFC tag?"),
            ResourceStringService.GetString(
                "Nfc.Confirm.Write.Body",
                "Meow Box will automatically back up the current 2044-byte tag image first (preserving an original factory backup), write only changed blocks in user EEPROM 0x0000-0x01FE, and verify the full read-back."),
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
            var writeResult = await Controller.WriteNfcNdefAsync(kind, trimmed, GetDefaultLanguageCode(), token);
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
        if (_isBusy || !CanAccessHardware() || !HasFactoryBackup())
        {
            return;
        }

        var confirmed = await ConfirmActionAsync(
            ResourceStringService.GetString("Nfc.Confirm.RestoreFactory.Title", "Restore original factory backup?"),
            ResourceStringService.GetString(
                "Nfc.Confirm.RestoreFactory.Body",
                "This will restore the first saved original-factory.bin image back to user EEPROM 0x0000-0x01FE and verify read-back."),
            ResourceStringService.GetString("Nfc.Confirm.RestoreFactory.Primary", "Restore original"));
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

    private void OnWriteInputChanged(object sender, object e)
    {
        UpdateWriteInputHints();
        SyncWriteButtonState();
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
                _ => ResourceStringService.GetString("Nfc.RecordKind.Other", "Data")
            };
            var typeSummary = string.IsNullOrWhiteSpace(record.Language)
                ? $"TNF={record.Tnf} · {record.Type}"
                : $"TNF={record.Tnf} · {record.Type} ({record.Language})";
            var showHex = !string.Equals(record.Kind, NfcRecordKind.Text, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(record.Kind, NfcRecordKind.Uri, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(record.PreviewHex);

            _recordItems.Add(new NfcRecordDisplayItem(
                kindLabel,
                typeSummary,
                string.Format(CultureInfo.CurrentCulture, "{0} B", record.PayloadLength),
                string.IsNullOrWhiteSpace(record.Value) ? record.PreviewHex : record.Value,
                record.PreviewHex,
                showHex ? Visibility.Visible : Visibility.Collapsed));
        }

        UpdateWriteInputHints();
    }

    private void SyncUiState()
    {
        var unknown = ResourceStringService.GetString("Battery.Overview.Unknown", "--");
        var status = _lastStatus;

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

        // Notice bar priority: service stopped -> hardware/driver missing -> transient operation message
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

        // Read card
        if (_lastRead is not null)
        {
            NfcReadSummaryText.Text = _lastRead.SummaryText;
            NfcReadMetricsPanel.Visibility = Visibility.Visible;
            NfcUsedBytesValueText.Text = string.Format(CultureInfo.CurrentCulture, "{0} / {1} B", _lastRead.UsedBytes, _lastRead.TotalBytes);
            NfcSha256ValueText.Text = _lastRead.Sha256;
            ToolTipService.SetToolTip(NfcSha256ValueText, _lastRead.Sha256);
            NfcRecordsList.Visibility = _recordItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            NfcReadSummaryText.Text = ResourceStringService.GetString("Nfc.Read.Prompt", "Click \"Read tag\" to inspect the current 2044-byte NTAG5 user EEPROM.");
            NfcReadMetricsPanel.Visibility = Visibility.Collapsed;
            NfcRecordsList.Visibility = Visibility.Collapsed;
        }

        var canAccess = CanAccessHardware() && !_isBusy;
        RefreshNfcStatusButton.IsEnabled = !_isBusy;
        ReadNfcButton.IsEnabled = canAccess;
        ExportNfcImageButton.IsEnabled = !_isBusy && _lastReadImage is { Length: Ntag5Memory.UserByteCount };
        ImportNfcImageButton.IsEnabled = canAccess;
        RestoreFactoryNfcButton.IsEnabled = canAccess && HasFactoryBackup();

        var backupCount = _lastRead?.BackupCount ?? _lastStatus?.BackupCount ?? 0;
        NfcBackupStatusText.Text = HasFactoryBackup()
            ? string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("Nfc.Backup.StatusWithFactory", "Original factory backup is safely preserved ({0} backup file(s) saved locally)."),
                backupCount)
            : ResourceStringService.GetString("Nfc.Backup.StatusNoFactory", "No backup created yet. Your first write automatically preserves an original factory backup.");

        SyncWriteButtonState();
    }

    private void UpdateWriteInputHints()
    {
        var kind = GetSelectedWriteKind();
        NfcWriteContentTextBox.PlaceholderText = kind == NfcRecordKind.Uri
            ? ResourceStringService.GetString("Nfc.Write.PlaceholderUri", "https://example.com")
            : ResourceStringService.GetString("Nfc.Write.PlaceholderText", "Enter text to store on the NFC tag");

        var content = NfcWriteContentTextBox.Text ?? string.Empty;
        var bytes = NdefCodec.MeasureEncodedType5Size(kind, content, GetDefaultLanguageCode(), _lastReadImage);
        NfcWriteByteCountText.Text = string.Format(
            CultureInfo.CurrentCulture,
            ResourceStringService.GetString("Nfc.Write.ByteCountFormat", "Estimated size: {0} / {1} B"),
            bytes,
            Ntag5Memory.UserByteCount);

        if (bytes > Ntag5Memory.UserByteCount)
        {
            NfcWriteByteCountText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 224, 92, 92));
        }
        else
        {
            NfcWriteByteCountText.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private void SyncWriteButtonState()
    {
        var kind = GetSelectedWriteKind();
        var content = NfcWriteContentTextBox.Text ?? string.Empty;
        var hasContent = !string.IsNullOrWhiteSpace(content);
        var bytes = NdefCodec.MeasureEncodedType5Size(kind, content, GetDefaultLanguageCode(), _lastReadImage);
        WriteNfcButton.IsEnabled = CanAccessHardware() && !_isBusy && hasContent && bytes <= Ntag5Memory.UserByteCount;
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

    private string GetSelectedWriteKind()
    {
        return (NfcWriteKindComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? NfcRecordKind.Text;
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

    private sealed record NfcRecordDisplayItem(
        string KindLabel,
        string TypeSummary,
        string SizeLabel,
        string PrimaryValue,
        string HexPreview,
        Visibility HexPreviewVisibility);
}
