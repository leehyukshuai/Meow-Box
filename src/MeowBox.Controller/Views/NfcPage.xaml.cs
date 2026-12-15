using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using MeowBox.Controller.Services;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static MeowBox.Core.Services.ResourceStringService;
using ActionItem = MeowBox.Controller.Views.NfcActionPickerDialog.ActionItem;
using Kind = MeowBox.Core.Models.NfcTagScenarioKind;

namespace MeowBox.Controller.Views;

public sealed partial class NfcPage : Page
{
    private enum StatusTone
    {
        Neutral,
        Ready,
        Busy,
        Warning,
        Error
    }

    private readonly TextBox[] _textFields;
    private CancellationTokenSource? _reading;
    private byte[]? _image;
    private Kind _selected = Kind.WebUrl;
    private StatusTone _currentTone = StatusTone.Neutral;
    private string _currentBadgeText = string.Empty;
    private bool _dirty;
    private bool _prefilling;
    private bool _writing;
    private bool _canRestore;
    private bool _ready;

    private static MeowBoxController Controller => App.Controller;

    public NfcPage()
    {
        InitializeComponent();
        Security.SelectedIndex = (int)NfcWifiAuthType.Wpa2Wpa3;
        _textFields = [Website, Ssid, Phone, Email, SmsBody, ContactName, ContactPhone, ContactEmail, ContactWebsite, Note, CustomLink, PackageName];
        foreach (var field in _textFields)
        {
            field.TextChanging += (_, _) => OnEdited();
        }

        Security.SelectionChanged += (_, _) => OnEdited();
        Password.PasswordChanged += (_, _) => OnEdited();
        ActualThemeChanged += (_, _) => ApplyStatusTone(_currentTone, _currentBadgeText);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Controller.PropertyChanged += OnControllerPropertyChanged;
        SelectAction(_selected);
        RefreshServiceState(force: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        _reading?.Cancel();
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeowBoxController.ServiceState) or nameof(MeowBoxController.WorkerElevated))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLoaded)
                {
                    RefreshServiceState();
                }
            });
        }
    }

    private void RefreshServiceState(bool force = false)
    {
        var ready = Controller.ServiceRunning && Controller.WorkerElevated;
        if (ready && _ready && !force)
        {
            return;
        }

        _ready = ready;
        _reading?.Cancel();
        _image = null;
        _canRestore = false;
        UpdateEditor();
        if (ready)
        {
            ShowStatus(
                "\uE8EC",
                GetString("Nfc.Reading", "Reading touchpad NFC…"),
                GetString("Nfc.Status.ReadingDescription", "Checking the current tap action."),
                tone: StatusTone.Busy,
                badgeText: GetString("Nfc.Badge.Reading", "Reading…"),
                busy: true);
            _ = ReadAsync();
            return;
        }

        // Service-stopped notice is handled uniformly by MainWindow.ServiceStoppedBanner.
        if (Controller.ServiceRunning &&
            !Controller.WorkerElevated &&
            Controller.ServiceState is not (WorkerServiceState.Starting or WorkerServiceState.Stopping))
        {
            ShowStatus(
                "\uE7BA",
                GetString("Nfc.Unknown", "Tap action unavailable"),
                GetString("Nfc.Restart", "Start the service with administrator permission to use NFC."),
                tone: StatusTone.Warning,
                badgeText: GetString("Nfc.Badge.AdminRequired", "Admin required"));
            return;
        }

        ShowStatus(
            "\uE8EC",
            GetString("Nfc.Unknown", "Tap action unavailable"),
            GetString("Nfc.Status.ServiceStoppedDescription", "Start the background service to view or update touchpad NFC."),
            tone: StatusTone.Neutral);
    }

    private async Task ReadAsync()
    {
        using var request = new CancellationTokenSource();
        _reading = request;
        try
        {
            var status = await Controller.GetNfcStatusAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!status.HardwarePresent || !status.DriverRunning || !status.DeviceAccessible)
            {
                ShowStatus(
                    "\uE7BA",
                    GetString("Nfc.Unknown", "Tap action unavailable"),
                    GetString("Nfc.Unavailable", "Touchpad NFC or its driver is unavailable."),
                    tone: StatusTone.Warning,
                    badgeText: GetString("Nfc.Badge.Unavailable", "Unavailable"));
                return;
            }

            var result = await Controller.ReadNfcTagAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            ApplyRead(result);
        }
        catch (Exception)
        {
            if (!request.IsCancellationRequested)
            {
                ShowStatus(
                    "\uE783",
                    GetString("Nfc.Unknown", "Tap action unavailable"),
                    GetString("Nfc.Error.ReadFailed", "Could not read touchpad NFC. Reopen this page to try again."),
                    tone: StatusTone.Error,
                    badgeText: GetString("Nfc.Badge.ReadFailed", "Read failed"));
            }
        }
        finally
        {
            if (_reading == request)
            {
                _reading = null;
            }
        }
    }

    private void ApplyRead(NfcReadResult result)
    {
        _image = Convert.FromBase64String(result.ImageBase64);
        var scenario = NdefCodec.DetectScenario(result.Records);
        var action = ActionItem.All.FirstOrDefault(item => item.Kind == scenario.Kind);
        var readyBadge = GetString("Nfc.Badge.Ready", "Ready ✓");
        if (scenario.Kind == Kind.XiaomiShare)
        {
            ShowStatus(
                "\uE72D",
                GetString("Nfc.Factory", "Xiaomi Share"),
                GetString("Nfc.FactoryDescription", "Tap a compatible phone to share with this PC."),
                tone: StatusTone.Ready,
                badgeText: readyBadge);
        }
        else if (action is not null)
        {
            var details = scenario.Kind == Kind.Wifi ? scenario.PrimaryDetail
                : string.Join("\n", new[] { scenario.PrimaryDetail, scenario.SecondaryDetail }.Where(s => !string.IsNullOrWhiteSpace(s)));
            ShowStatus(
                action.IconGlyph,
                action.Label,
                action.Description,
                details,
                tone: StatusTone.Ready,
                badgeText: readyBadge);
        }
        else
        {
            ShowStatus(
                "\uE8EC",
                GetString("Nfc.Other", "Other content"),
                GetString("Nfc.OtherDescription", "Meow Box can’t display this tap action."),
                tone: StatusTone.Ready,
                badgeText: readyBadge);
        }

        _canRestore = result.HasFactoryBackup && !result.MatchesFactoryBackup;
        if (!_dirty)
        {
            Prefill(scenario, action?.Kind ?? Kind.WebUrl);
        }

        UpdateEditor();
    }

    private void ShowStatus(
        string glyph,
        string title,
        string description = "",
        string details = "",
        StatusTone tone = StatusTone.Neutral,
        string badgeText = "",
        bool busy = false,
        bool preserveDetails = false)
    {
        CurrentIcon.Glyph = glyph;
        CurrentIcon.Visibility = VisibleWhen(!busy);
        CurrentProgressRing.IsActive = busy;
        CurrentProgressRing.Visibility = VisibleWhen(busy);
        CurrentTitle.Text = title;
        CurrentDescription.Text = description;
        CurrentDescription.Visibility = VisibleWhen(description.Length > 0);
        if (preserveDetails)
        {
            DetailsInset.Opacity = busy ? 0.55 : 0.72;
        }
        else
        {
            DetailsInset.Opacity = 1.0;
            CurrentDetails.Text = details;
            DetailsInset.Visibility = VisibleWhen(details.Length > 0);
        }

        ApplyStatusTone(tone, badgeText);
    }

    private void ApplyStatusTone(StatusTone tone, string badgeText)
    {
        _currentTone = tone;
        _currentBadgeText = badgeText;

        var iconContainerKey = tone switch
        {
            StatusTone.Warning => "WarningBannerBackgroundBrush",
            StatusTone.Error => "NfcStatusErrorBackgroundBrush",
            _ => "ShellInfoSoftBrush"
        };
        var iconForegroundKey = tone switch
        {
            StatusTone.Warning => "WarningBannerIconBrush",
            StatusTone.Error => "NfcStatusErrorForegroundBrush",
            _ => "TextFillColorPrimaryBrush"
        };

        CurrentIconContainer.Background = ResolveThemeBrush(iconContainerKey);
        CurrentIcon.Foreground = ResolveThemeBrush(iconForegroundKey);

        if (string.IsNullOrWhiteSpace(badgeText))
        {
            CurrentStatusBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var (bgKey, borderKey, fgKey) = tone switch
        {
            StatusTone.Ready => ("NfcStatusReadyBackgroundBrush", "NfcStatusReadyBorderBrush", "NfcStatusReadyForegroundBrush"),
            StatusTone.Busy => ("NfcStatusBusyBackgroundBrush", "NfcStatusBusyBorderBrush", "NfcStatusBusyForegroundBrush"),
            StatusTone.Warning => ("WarningBannerBackgroundBrush", "WarningBannerBorderBrush", "WarningBannerForegroundBrush"),
            StatusTone.Error => ("NfcStatusErrorBackgroundBrush", "NfcStatusErrorBorderBrush", "NfcStatusErrorForegroundBrush"),
            _ => ("LayerFillColorAltBrush", "DividerStrokeColorDefaultBrush", "TextFillColorSecondaryBrush")
        };

        CurrentStatusBadge.Background = ResolveThemeBrush(bgKey);
        CurrentStatusBadge.BorderBrush = ResolveThemeBrush(borderKey);
        CurrentStatusBadgeText.Foreground = ResolveThemeBrush(fgKey);
        CurrentStatusBadgeText.Text = badgeText;
        CurrentStatusBadge.Visibility = Visibility.Visible;
    }

    private static Brush? ResolveThemeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    private void Prefill(NfcDetectedScenario scenario, Kind kind)
    {
        _prefilling = true;
        foreach (var field in _textFields)
        {
            field.Text = string.Empty;
        }

        // The detected password is a mask and must never be written back as a credential.
        Password.Password = string.Empty;
        Security.SelectedIndex = (int)(scenario.WifiConfig?.AuthType ?? NfcWifiAuthType.Wpa2Wpa3);
        switch (scenario.Kind)
        {
            case Kind.WebUrl: Website.Text = scenario.PrimaryDetail; break;
            case Kind.Wifi: Ssid.Text = scenario.PrimaryDetail; break;
            case Kind.PhoneCall: Phone.Text = scenario.PrimaryDetail; break;
            case Kind.Email: Email.Text = scenario.PrimaryDetail; break;
            case Kind.Sms:
                Phone.Text = scenario.PrimaryDetail;
                SmsBody.Text = scenario.SecondaryDetail;
                break;
            case Kind.ContactCard when scenario.Contact is { } contact:
                ContactName.Text = contact.Name;
                ContactPhone.Text = contact.Phone;
                ContactEmail.Text = contact.Email;
                ContactWebsite.Text = contact.Website;
                break;
            case Kind.TextNote: Note.Text = scenario.PrimaryDetail; break;
            case Kind.CustomUri: CustomLink.Text = scenario.PrimaryDetail; break;
            case Kind.AndroidApp: PackageName.Text = scenario.PrimaryDetail; break;
        }

        _prefilling = false;
        SelectAction(kind);
    }

    private async void OnChooseActionClick(object sender, RoutedEventArgs e)
    {
        var dialog = new NfcActionPickerDialog(_selected, _canRestore)
        {
            XamlRoot = XamlRoot,
            RequestedTheme = App.ThemeService.GetResolvedTheme()
        };
        await dialog.ShowAsync();
        if (!dialog.WasConfirmed)
        {
            return;
        }

        if (dialog.RestoreFactoryRequested)
        {
            await WriteAsync(restore: true);
            return;
        }

        if (dialog.SelectedAction is { } kind && kind != _selected)
        {
            _dirty = true;
            SelectAction(kind);
            UpdateEditor();
        }
    }

    private void SelectAction(Kind kind)
    {
        _selected = kind;
        var action = ActionItem.All.First(item => item.Kind == kind);
        ActionName.Text = action.Label;
        ActionDescription.Text = action.Description;
        ActionIcon.Glyph = action.IconGlyph;
        Website.Visibility = VisibleWhen(kind == Kind.WebUrl);
        WifiFields.Visibility = VisibleWhen(kind == Kind.Wifi);
        BlankHint.Visibility = VisibleWhen(kind == Kind.Empty);
        Phone.Visibility = VisibleWhen(kind is Kind.PhoneCall or Kind.Sms);
        Email.Visibility = VisibleWhen(kind == Kind.Email);
        SmsBody.Visibility = VisibleWhen(kind == Kind.Sms);
        ContactFields.Visibility = VisibleWhen(kind == Kind.ContactCard);
        Note.Visibility = VisibleWhen(kind == Kind.TextNote);
        CustomLink.Visibility = VisibleWhen(kind == Kind.CustomUri);
        PackageName.Visibility = VisibleWhen(kind == Kind.AndroidApp);
    }

    private void OnEdited()
    {
        if (!_prefilling && IsLoaded)
        {
            _dirty = true;
            UpdateEditor();
        }
    }

    private void UpdateEditor()
    {
        Password.Visibility = VisibleWhen(Security.SelectedIndex != (int)NfcWifiAuthType.Open);
        Fields.IsEnabled = !_writing;
        ChooseActionButton.IsEnabled = !_writing;
        var draft = EncodeDraft(out var error);
        Validation.Text = error;
        Validation.Visibility = VisibleWhen(error.Length > 0);
        WriteNfcButton.IsEnabled = !_writing && _image is not null && draft is not null;
    }

    private byte[]? EncodeDraft(out string error)
    {
        error = string.Empty;
        try
        {
            string uri;
            switch (_selected)
            {
                case Kind.Empty:
                    return NdefCodec.EncodeType5BlankImage(_image);
                case Kind.Wifi:
                    var auth = (NfcWifiAuthType)Security.SelectedIndex;
                    var password = auth == NfcWifiAuthType.Open ? string.Empty : Password.Password;
                    var ssid = Ssid.Text.Trim();
                    if (Encoding.UTF8.GetByteCount(ssid) > 32)
                    {
                        error = GetString("Nfc.Validation.Ssid", "The network name is too long.");
                        return null;
                    }

                    if (Encoding.UTF8.GetByteCount(password) > 64)
                    {
                        error = GetString("Nfc.Validation.Password", "The password is too long.");
                        return null;
                    }

                    if (ssid.Length == 0 || (auth != NfcWifiAuthType.Open && password.Length == 0))
                    {
                        return null;
                    }

                    return NdefCodec.EncodeType5WifiImage(new NfcWifiConfig(ssid, password, auth), _image);
                case Kind.ContactCard:
                    var contact = new NfcVCardContact(ContactName.Text, ContactPhone.Text, ContactEmail.Text, ContactWebsite.Text);
                    if (string.IsNullOrWhiteSpace(contact.Name) && string.IsNullOrWhiteSpace(contact.Phone) &&
                        string.IsNullOrWhiteSpace(contact.Email) && string.IsNullOrWhiteSpace(contact.Website))
                    {
                        return null;
                    }

                    return NdefCodec.EncodeType5VCardImage(contact, _image);
                case Kind.TextNote:
                    return string.IsNullOrWhiteSpace(Note.Text) ? null :
                        NdefCodec.EncodeType5TextImage(Note.Text, GetCurrentLanguageTag()[..2], _image);
                case Kind.AndroidApp:
                    var package = PackageName.Text.Trim();
                    if (package.Length == 0)
                    {
                        return null;
                    }

                    if (!Regex.IsMatch(package, @"^[a-zA-Z][a-zA-Z0-9_]*(\.[a-zA-Z][a-zA-Z0-9_]*)+$"))
                    {
                        error = GetString("Nfc.Validation.Package", "Enter a package name such as com.tencent.mm.");
                        return null;
                    }

                    return NdefCodec.EncodeType5AndroidAppImage(package, _image);
                case Kind.WebUrl:
                    uri = NdefCodec.NormalizeWebUrl(Website.Text);
                    if (uri.Length > 0 && (!Uri.TryCreate(uri, UriKind.Absolute, out var site) ||
                        site.Scheme is not ("https" or "http") || site.Host.Length == 0))
                    {
                        error = GetString("Nfc.Validation.Website", "Enter a valid website address.");
                        return null;
                    }
                    break;
                case Kind.CustomUri:
                    uri = CustomLink.Text.Trim();
                    if (uri.Length > 0 && !NdefCodec.IsCustomUri(uri))
                    {
                        error = GetString("Nfc.Validation.Link", "Enter an app link such as weixin://.");
                        return null;
                    }
                    break;
                case Kind.PhoneCall: uri = NdefCodec.NormalizeTelUri(Phone.Text); break;
                case Kind.Email: uri = NdefCodec.NormalizeMailtoUri(Email.Text); break;
                case Kind.Sms: uri = NdefCodec.NormalizeSmsUri(Phone.Text, SmsBody.Text); break;
                default: return null;
            }

            return uri.Length == 0 ? null : NdefCodec.EncodeType5UriImage(uri, _image);
        }
        catch (InvalidOperationException)
        {
            error = GetString("Nfc.Validation.TooLong", "This content is too long for the tag. Shorten it and try again.");
            return null;
        }
    }

    private async void OnWriteClick(object sender, RoutedEventArgs e) => await WriteAsync(restore: false);

    private async Task WriteAsync(bool restore)
    {
        var source = _image;
        var target = restore ? null : EncodeDraft(out _);
        if (_writing || source is null || (restore ? !_canRestore : target is null))
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = App.ThemeService.GetResolvedTheme(),
            Title = restore ? GetString("Nfc.Confirm.Restore", "Restore the original tap action?")
                : GetString("Nfc.Confirm.Write", "Update touchpad NFC?"),
            Content = restore ? GetString("Nfc.Confirm.RestoreBody", "The saved original will replace the current action.")
                : _selected == Kind.Wifi ? GetString("Nfc.Confirm.WifiBody", "Anyone who scans the tag can read these network details.")
                : GetString("Nfc.Confirm.WriteBody", "This will replace the current tap action."),
            PrimaryButtonText = restore
                ? GetString("Nfc.Confirm.RestorePrimary", "Restore factory")
                : GetString("NfcWriteButton.Content", "Write to touchpad"),
            CloseButtonText = GetString("Dialog.Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !IsLoaded || source != _image)
        {
            return;
        }

        _writing = true;
        UpdateEditor();
        ShowStatus(
            "\uE8EC",
            restore
                ? GetString("Nfc.Status.Restoring", "Restoring factory default…")
                : GetString("Nfc.Status.Writing", "Writing to touchpad…"),
            restore
                ? GetString("Nfc.Status.RestoringDescription", "Will verify automatically once complete.")
                : GetString("Nfc.Status.WritingDescription", "Will verify automatically once complete."),
            tone: StatusTone.Busy,
            badgeText: restore
                ? GetString("Nfc.Badge.Restoring", "Restoring…")
                : GetString("Nfc.Badge.Writing", "Writing…"),
            busy: true,
            preserveDetails: true);
        try
        {
            var result = restore ? await Controller.RestoreNfcFactoryBackupAsync()
                : await Controller.RestoreNfcImageAsync(target!);
            if (result is not { Verified: true, ReadBack: { } readBack })
            {
                throw new IOException();
            }

            if (IsLoaded && source == _image)
            {
                _dirty = false;
                ApplyRead(readBack);
            }
        }
        catch (Exception)
        {
            if (IsLoaded && source == _image)
            {
                // Keep the user's draft intact and surface the error in-place without layout shift,
                // while silently refreshing the tag snapshot so a retry writes against fresh EEPROM bytes.
                _dirty = true;
                ShowStatus(
                    "\uE783",
                    restore
                        ? GetString("Nfc.Error.RestoreFailed", "Could not restore the original tap action.")
                        : GetString("Nfc.Error.WriteFailed", "Could not update touchpad NFC."),
                    GetString("Nfc.Status.RetryHint", "Check that the service is running and try again."),
                    tone: StatusTone.Error,
                    badgeText: restore
                        ? GetString("Nfc.Badge.RestoreFailed", "Restore failed")
                        : GetString("Nfc.Badge.Failed", "Write failed"),
                    preserveDetails: true);
                _ = RefreshImageSilentlyAsync();
            }
        }
        finally
        {
            _writing = false;
            UpdateEditor();
        }
    }

    private async Task RefreshImageSilentlyAsync()
    {
        using var request = new CancellationTokenSource();
        _reading?.Cancel();
        _reading = request;
        try
        {
            var result = await Controller.ReadNfcTagAsync(request.Token);
            if (!request.IsCancellationRequested && IsLoaded)
            {
                _image = Convert.FromBase64String(result.ImageBase64);
                _canRestore = result.HasFactoryBackup && !result.MatchesFactoryBackup;
                UpdateEditor();
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            if (_reading == request)
            {
                _reading = null;
            }
        }
    }

    private static Visibility VisibleWhen(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;
}
