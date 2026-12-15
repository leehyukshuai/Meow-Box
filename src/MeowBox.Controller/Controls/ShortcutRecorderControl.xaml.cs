using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MeowBox.Controller.ViewModels;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace MeowBox.Controller.Controls;

public sealed partial class ShortcutRecorderControl : UserControl
{
    public static readonly DependencyProperty ActionProperty = DependencyProperty.Register(
        nameof(Action),
        typeof(ActionDefinitionViewModel),
        typeof(ShortcutRecorderControl),
        new PropertyMetadata(null, OnActionChanged));

    public static readonly DependencyProperty RecordButtonAutomationIdProperty = DependencyProperty.Register(
        nameof(RecordButtonAutomationId),
        typeof(string),
        typeof(ShortcutRecorderControl),
        new PropertyMetadata("RecordShortcutButton", OnRecordButtonAutomationIdChanged));

    private ActionDefinitionViewModel? _subscribedAction;
    private bool _isLoaded;
    private bool _isRecording;
    private bool _isManualExpanded;
    private bool _isSyncingManualControls;
    private string? _errorMessage;
    private List<string> _liveHeldModifiers = new();
    private List<StandardKeyGroupOption>? _groupItemsCache;

    public ShortcutRecorderControl()
    {
        InitializeComponent();
        AutomationProperties.SetAutomationId(RecordButton, RecordButtonAutomationId);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
        ApplyStaticLabels();
        UpdateVisualState();
    }

    public event EventHandler? ShortcutRecorded;

    public ActionDefinitionViewModel? Action
    {
        get => (ActionDefinitionViewModel?)GetValue(ActionProperty);
        set => SetValue(ActionProperty, value);
    }

    public string RecordButtonAutomationId
    {
        get => (string)GetValue(RecordButtonAutomationIdProperty);
        set => SetValue(RecordButtonAutomationIdProperty, value);
    }

    public bool IsRecording => _isRecording;

    public bool IsManualExpanded => _isManualExpanded;

    public void CancelRecording()
    {
        if (!_isRecording && string.IsNullOrEmpty(_errorMessage) && _liveHeldModifiers.Count == 0)
        {
            return;
        }

        _isRecording = false;
        _errorMessage = null;
        _liveHeldModifiers.Clear();
        UpdateVisualState();
    }

    private static void OnActionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ShortcutRecorderControl control)
        {
            control.HandleActionChanged(e.NewValue as ActionDefinitionViewModel);
        }
    }

    private static void OnRecordButtonAutomationIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ShortcutRecorderControl control && e.NewValue is string id && !string.IsNullOrWhiteSpace(id))
        {
            AutomationProperties.SetAutomationId(control.RecordButton, id);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        App.ThemeService.ResolvedThemeChanged += OnResolvedThemeChanged;
        AttachAction(Action);
        ApplyStaticLabels();
        SyncManualControlsFromAction();
        UpdateVisualState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        App.ThemeService.ResolvedThemeChanged -= OnResolvedThemeChanged;
        DetachAction();
        CancelRecording();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateVisualState();
    }

    private void OnResolvedThemeChanged(object? sender, ElementTheme e)
    {
        UpdateVisualState();
    }

    private void HandleActionChanged(ActionDefinitionViewModel? newAction)
    {
        CancelRecording();
        SetManualExpanded(false);
        if (_isLoaded)
        {
            AttachAction(newAction);
        }

        SyncManualControlsFromAction();
        UpdateVisualState();
    }

    private void AttachAction(ActionDefinitionViewModel? action)
    {
        if (ReferenceEquals(_subscribedAction, action))
        {
            return;
        }

        DetachAction();
        _subscribedAction = action;
        if (_subscribedAction is not null)
        {
            _subscribedAction.PropertyChanged += OnActionPropertyChanged;
        }
    }

    private void DetachAction()
    {
        if (_subscribedAction is not null)
        {
            _subscribedAction.PropertyChanged -= OnActionPropertyChanged;
            _subscribedAction = null;
        }
    }

    private void OnActionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ActionDefinitionViewModel.PrimaryKey) or
            nameof(ActionDefinitionViewModel.PrimaryKeyGroup) or
            nameof(ActionDefinitionViewModel.ModifierSelectionSignature) or
            nameof(ActionDefinitionViewModel.Type))
        {
            SyncManualControlsFromAction();
            UpdateVisualState();
        }
    }

    private void OnRecordButtonClick(object sender, RoutedEventArgs e)
    {
        if (_isRecording)
        {
            CancelRecording();
            return;
        }

        _isRecording = true;
        _errorMessage = null;
        _liveHeldModifiers.Clear();
        UpdateVisualState();
        RecordButton.Focus(FocusState.Programmatic);
    }

    private void OnRecordButtonLostFocus(object sender, RoutedEventArgs e)
    {
        CancelRecording();
    }

    private void OnRecordButtonPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isRecording)
        {
            return;
        }

        e.Handled = true;
        var vk = (ushort)e.Key;
        var modifiers = GetPressedModifiers();

        // Bare Escape cancels recording cleanly without modifying the existing shortcut.
        if (e.Key == VirtualKey.Escape && modifiers.Count == 0)
        {
            CancelRecording();
            return;
        }

        // Pure modifier press: never commit an isolated modifier; show live held keycaps instead.
        if (IsModifierVirtualKey(vk))
        {
            _errorMessage = null;
            _liveHeldModifiers = modifiers;
            UpdateVisualState();
            return;
        }

        var option = StandardKeyCatalog.GetOptionByVirtualKey(vk);
        if (option is null)
        {
            _errorMessage = ResourceStringService.GetString(
                "ShortcutRecorder.UnsupportedKey",
                "Key not supported — try another key or Esc to cancel");
            UpdateVisualState();
            return;
        }

        _isRecording = false;
        _errorMessage = null;
        _liveHeldModifiers.Clear();

        if (Action is not null)
        {
            Action.ApplyKeyChord(option.Key, modifiers);
            ShortcutRecorded?.Invoke(this, EventArgs.Empty);
        }

        SyncManualControlsFromAction();
        UpdateVisualState();
    }

    private void OnRecordButtonKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!_isRecording)
        {
            return;
        }

        e.Handled = true;
        if (IsModifierVirtualKey((ushort)e.Key))
        {
            _liveHeldModifiers = GetPressedModifiers();
            UpdateVisualState();
        }
    }

    private void OnManualToggleClick(object sender, RoutedEventArgs e)
    {
        SetManualExpanded(!_isManualExpanded);
    }

    private void SetManualExpanded(bool expanded)
    {
        _isManualExpanded = expanded;
        ManualEditorPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ManualToggleChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
    }

    private void OnModifierToggleClick(object sender, RoutedEventArgs e)
    {
        if (_isSyncingManualControls || Action is null || sender is not ToggleButton toggle || toggle.Tag is not string modifierKey)
        {
            return;
        }

        Action.SetModifier(modifierKey, toggle.IsChecked == true);
    }

    private void OnPrimaryKeyGroupSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingManualControls || Action is null)
        {
            return;
        }

        if (PrimaryKeyGroupComboBox.SelectedItem is StandardKeyGroupOption selectedGroup)
        {
            Action.KeyChordEditor.SelectedGroup = selectedGroup;
        }
    }

    private void OnPrimaryKeySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingManualControls || Action is null)
        {
            return;
        }

        if (PrimaryKeyComboBox.SelectedItem is StandardKeyOption selectedKey)
        {
            Action.KeyChordEditor.SelectedPrimaryKey = selectedKey;
        }
    }

    private void ApplyStaticLabels()
    {
        PlaceholderText.Text = ResourceStringService.GetString("ShortcutRecorder.Placeholder", "Click to record shortcut");
        ManualToggleLabel.Text = ResourceStringService.GetString("ShortcutRecorder.ManualTweak", "Manual tweak");
        ManualHintText.Text = ResourceStringService.GetString(
            "ShortcutRecorder.ManualHint",
            "Adjust modifiers and primary key manually (useful for system-intercepted hotkeys such as Win+H).");
        ModifiersHeaderText.Text = ResourceStringService.GetString("KeyChord.Modifiers.Header", "Modifiers");

        CtrlModifierButton.Content = StandardKeyCatalog.GetModifierLabel(KeyChordModifier.Control);
        ShiftModifierButton.Content = StandardKeyCatalog.GetModifierLabel(KeyChordModifier.Shift);
        AltModifierButton.Content = StandardKeyCatalog.GetModifierLabel(KeyChordModifier.Alt);
        WinModifierButton.Content = StandardKeyCatalog.GetModifierLabel(KeyChordModifier.Windows);
    }

    private void SyncManualControlsFromAction()
    {
        _isSyncingManualControls = true;
        try
        {
            var action = Action;
            if (action is null)
            {
                CtrlModifierButton.IsChecked = false;
                ShiftModifierButton.IsChecked = false;
                AltModifierButton.IsChecked = false;
                WinModifierButton.IsChecked = false;
                PrimaryKeyGroupComboBox.SelectedItem = null;
                PrimaryKeyComboBox.SelectedItem = null;
                return;
            }

            CtrlModifierButton.IsChecked = action.HasModifier(KeyChordModifier.Control);
            ShiftModifierButton.IsChecked = action.HasModifier(KeyChordModifier.Shift);
            AltModifierButton.IsChecked = action.HasModifier(KeyChordModifier.Alt);
            WinModifierButton.IsChecked = action.HasModifier(KeyChordModifier.Windows);

            var editor = action.KeyChordEditor;
            if (_groupItemsCache is null || _groupItemsCache.Count != editor.Groups.Count ||
                (_groupItemsCache.Count > 0 && !string.Equals(_groupItemsCache[0].Label, editor.Groups[0].Label, StringComparison.Ordinal)))
            {
                _groupItemsCache = new List<StandardKeyGroupOption>(editor.Groups);
                PrimaryKeyGroupComboBox.ItemsSource = _groupItemsCache;
            }

            if (!ReferenceEquals(PrimaryKeyComboBox.ItemsSource, editor.FilteredPrimaryKeys))
            {
                PrimaryKeyComboBox.ItemsSource = editor.FilteredPrimaryKeys;
            }

            PrimaryKeyGroupComboBox.SelectedItem = editor.SelectedGroup;
            PrimaryKeyComboBox.SelectedItem = editor.SelectedPrimaryKey;
        }
        finally
        {
            _isSyncingManualControls = false;
        }
    }

    private void UpdateVisualState()
    {
        var palette = ResolvePalette();

        RebuildKeycaps(palette);

        var statusLabel = _isRecording
            ? ResourceStringService.GetString("ShortcutRecorder.ListeningShort", "Press keys · Esc to cancel")
            : ResourceStringService.GetString("ShortcutRecorder.ClickToRecord", "Click to record");

        RecordButtonLabel.Text = statusLabel;
        RecordButtonLabel.Foreground = new SolidColorBrush(_isRecording ? palette.AccentText : palette.SubtleText);
        RecordButtonIcon.Visibility = _isRecording ? Visibility.Collapsed : Visibility.Visible;
        RecordButtonIcon.Foreground = new SolidColorBrush(palette.SubtleText);
        RecordingDot.Visibility = _isRecording ? Visibility.Visible : Visibility.Collapsed;
        RecordingDot.Fill = new SolidColorBrush(palette.AccentDot);

        StatusPillBorder.Background = new SolidColorBrush(_isRecording ? palette.StatusPillActiveBackground : palette.StatusPillBackground);
        StatusPillBorder.BorderBrush = new SolidColorBrush(_isRecording ? palette.StatusPillActiveBorder : palette.StatusPillBorder);

        var chordText = Action?.KeyChordDisplayText;
        var accessibleName = _isRecording
            ? statusLabel
            : string.IsNullOrWhiteSpace(chordText)
                ? statusLabel
                : $"{chordText} — {statusLabel}";
        AutomationProperties.SetName(RecordButton, accessibleName);

        if (_isRecording &&
            Application.Current?.Resources is { } resources &&
            resources.TryGetValue("AppPickerSelectedBackgroundBrush", out var bgObj) &&
            bgObj is Brush bg &&
            resources.TryGetValue("AppPickerSelectedBorderBrush", out var borderObj) &&
            borderObj is Brush border)
        {
            RecordButton.Background = bg;
            RecordButton.BorderBrush = border;
            RecordButton.BorderThickness = new Thickness(1.5);
        }
        else
        {
            RecordButton.ClearValue(Control.BackgroundProperty);
            RecordButton.ClearValue(Control.BorderBrushProperty);
            RecordButton.BorderThickness = new Thickness(1);
        }

        if (!string.IsNullOrWhiteSpace(_errorMessage))
        {
            ErrorStatusText.Text = _errorMessage;
            ErrorStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorStatusText.Text = string.Empty;
            ErrorStatusText.Visibility = Visibility.Collapsed;
        }
    }

    private void RebuildKeycaps(KeycapPalette palette)
    {
        KeycapsPanel.Children.Clear();

        if (_isRecording)
        {
            if (_liveHeldModifiers.Count > 0)
            {
                var labels = _liveHeldModifiers
                    .Select(StandardKeyCatalog.GetModifierLabel)
                    .Where(static label => !string.IsNullOrWhiteSpace(label))
                    .ToList();

                AddKeycapSequence(labels, trailingPlaceholder: "...", accentStyle: true, palette);
                KeycapsViewbox.Visibility = Visibility.Visible;
                PlaceholderPanel.Visibility = Visibility.Collapsed;
                return;
            }

            // While listening before any key is pressed, show current keycaps dimmed or a clean listening prompt.
            var existingLabels = CollectCurrentActionLabels(out var missingPrimaryKey);
            if (existingLabels.Count > 0)
            {
                AddKeycapSequence(
                    existingLabels,
                    trailingPlaceholder: missingPrimaryKey
                        ? ResourceStringService.GetString("ShortcutRecorder.PrimaryKeyNeeded", "Key?")
                        : null,
                    accentStyle: false,
                    palette,
                    dimmed: true);
                KeycapsViewbox.Visibility = Visibility.Visible;
                PlaceholderPanel.Visibility = Visibility.Collapsed;
                return;
            }

            PlaceholderText.Text = ResourceStringService.GetString("ShortcutRecorder.ListeningShort", "Press keys · Esc to cancel");
            KeycapsViewbox.Visibility = Visibility.Collapsed;
            PlaceholderPanel.Visibility = Visibility.Visible;
            return;
        }

        var keyLabels = CollectCurrentActionLabels(out var needsPrimaryKey);
        if (keyLabels.Count == 0)
        {
            PlaceholderText.Text = ResourceStringService.GetString("ShortcutRecorder.Placeholder", "Click to record shortcut");
            KeycapsViewbox.Visibility = Visibility.Collapsed;
            PlaceholderPanel.Visibility = Visibility.Visible;
            return;
        }

        AddKeycapSequence(
            keyLabels,
            trailingPlaceholder: needsPrimaryKey
                ? ResourceStringService.GetString("ShortcutRecorder.PrimaryKeyNeeded", "Key?")
                : null,
            accentStyle: false,
            palette);
        KeycapsViewbox.Visibility = Visibility.Visible;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
    }

    private List<string> CollectCurrentActionLabels(out bool needsPrimaryKey)
    {
        needsPrimaryKey = false;
        var labels = new List<string>(5);
        var action = Action;
        if (action is null)
        {
            return labels;
        }

        foreach (var modifier in StandardKeyCatalog.ModifierOptions)
        {
            if (action.HasModifier(modifier.Key))
            {
                labels.Add(modifier.Label);
            }
        }

        if (!string.IsNullOrWhiteSpace(action.PrimaryKey))
        {
            labels.Add(StandardKeyCatalog.GetLabel(action.PrimaryKey));
        }
        else if (labels.Count > 0)
        {
            needsPrimaryKey = true;
        }

        return labels;
    }

    private void AddKeycapSequence(
        List<string> labels,
        string? trailingPlaceholder,
        bool accentStyle,
        KeycapPalette palette,
        bool dimmed = false)
    {
        for (var i = 0; i < labels.Count; i++)
        {
            if (i > 0)
            {
                KeycapsPanel.Children.Add(CreatePlusSeparator(palette, dimmed));
            }

            KeycapsPanel.Children.Add(CreateKeycapElement(labels[i], accentStyle, isPlaceholder: false, palette, dimmed));
        }

        if (!string.IsNullOrWhiteSpace(trailingPlaceholder))
        {
            if (labels.Count > 0)
            {
                KeycapsPanel.Children.Add(CreatePlusSeparator(palette, dimmed));
            }

            KeycapsPanel.Children.Add(CreateKeycapElement(trailingPlaceholder, accentStyle, isPlaceholder: true, palette, dimmed));
        }
    }

    private static TextBlock CreatePlusSeparator(KeycapPalette palette, bool dimmed)
    {
        return new TextBlock
        {
            Text = "+",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(palette.PlusColor),
            Opacity = dimmed ? 0.42 : 0.72,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static Border CreateKeycapElement(
        string text,
        bool accentStyle,
        bool isPlaceholder,
        KeycapPalette palette,
        bool dimmed)
    {
        var faceColor = accentStyle
            ? palette.ActiveCapFace
            : isPlaceholder
                ? palette.PlaceholderCapFace
                : palette.CapFace;
        var lipColor = accentStyle
            ? palette.ActiveCapLip
            : isPlaceholder
                ? palette.PlaceholderCapLip
                : palette.CapLip;
        var borderColor = accentStyle
            ? palette.ActiveCapBorder
            : isPlaceholder
                ? palette.PlaceholderCapBorder
                : palette.CapBorder;
        var textColor = accentStyle
            ? palette.AccentText
            : isPlaceholder
                ? palette.SubtleText
                : palette.CapText;

        var innerFace = new Border
        {
            MinWidth = 28,
            Padding = new Thickness(9, 4, 9, 4),
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(faceColor),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(textColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        return new Border
        {
            Padding = new Thickness(0, 0, 0, 2),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(lipColor),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(1),
            Opacity = dimmed ? 0.56 : 1.0,
            Child = innerFace
        };
    }

    private KeycapPalette ResolvePalette()
    {
        var isLight = ActualTheme == ElementTheme.Light ||
                      (ActualTheme == ElementTheme.Default && App.ThemeService.GetResolvedTheme() == ElementTheme.Light);

        return isLight
            ? new KeycapPalette(
                CapFace: ColorHelper.FromArgb(255, 255, 253, 249),
                CapLip: ColorHelper.FromArgb(255, 222, 212, 198),
                CapBorder: ColorHelper.FromArgb(255, 206, 194, 178),
                CapText: ColorHelper.FromArgb(255, 34, 38, 45),
                ActiveCapFace: ColorHelper.FromArgb(255, 236, 246, 254),
                ActiveCapLip: ColorHelper.FromArgb(255, 178, 212, 240),
                ActiveCapBorder: ColorHelper.FromArgb(255, 76, 152, 218),
                PlaceholderCapFace: ColorHelper.FromArgb(255, 245, 240, 232),
                PlaceholderCapLip: ColorHelper.FromArgb(255, 224, 215, 202),
                PlaceholderCapBorder: ColorHelper.FromArgb(255, 206, 195, 180),
                PlusColor: ColorHelper.FromArgb(255, 114, 108, 98),
                SubtleText: ColorHelper.FromArgb(255, 96, 104, 115),
                AccentText: ColorHelper.FromArgb(255, 0, 95, 178),
                AccentDot: ColorHelper.FromArgb(255, 0, 120, 212),
                StatusPillBackground: ColorHelper.FromArgb(140, 238, 231, 220),
                StatusPillBorder: ColorHelper.FromArgb(255, 216, 206, 192),
                StatusPillActiveBackground: ColorHelper.FromArgb(40, 0, 120, 212),
                StatusPillActiveBorder: ColorHelper.FromArgb(120, 0, 120, 212))
            : new KeycapPalette(
                CapFace: ColorHelper.FromArgb(255, 44, 51, 63),
                CapLip: ColorHelper.FromArgb(255, 18, 22, 29),
                CapBorder: ColorHelper.FromArgb(255, 70, 80, 97),
                CapText: ColorHelper.FromArgb(255, 243, 246, 250),
                ActiveCapFace: ColorHelper.FromArgb(255, 32, 62, 92),
                ActiveCapLip: ColorHelper.FromArgb(255, 18, 37, 56),
                ActiveCapBorder: ColorHelper.FromArgb(255, 92, 174, 255),
                PlaceholderCapFace: ColorHelper.FromArgb(255, 32, 37, 46),
                PlaceholderCapLip: ColorHelper.FromArgb(255, 18, 21, 27),
                PlaceholderCapBorder: ColorHelper.FromArgb(255, 58, 67, 82),
                PlusColor: ColorHelper.FromArgb(255, 165, 174, 188),
                SubtleText: ColorHelper.FromArgb(255, 195, 202, 213),
                AccentText: ColorHelper.FromArgb(255, 152, 208, 255),
                AccentDot: ColorHelper.FromArgb(255, 96, 184, 255),
                StatusPillBackground: ColorHelper.FromArgb(140, 38, 44, 54),
                StatusPillBorder: ColorHelper.FromArgb(255, 58, 67, 82),
                StatusPillActiveBackground: ColorHelper.FromArgb(46, 96, 184, 255),
                StatusPillActiveBorder: ColorHelper.FromArgb(140, 96, 184, 255));
    }

    private static List<string> GetPressedModifiers()
    {
        var modifiers = new List<string>(4);
        if (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.LeftControl) || IsKeyDown(VirtualKey.RightControl))
        {
            modifiers.Add(KeyChordModifier.Control);
        }

        if (IsKeyDown(VirtualKey.Shift) || IsKeyDown(VirtualKey.LeftShift) || IsKeyDown(VirtualKey.RightShift))
        {
            modifiers.Add(KeyChordModifier.Shift);
        }

        if (IsKeyDown(VirtualKey.Menu) || IsKeyDown(VirtualKey.LeftMenu) || IsKeyDown(VirtualKey.RightMenu))
        {
            modifiers.Add(KeyChordModifier.Alt);
        }

        if (IsKeyDown(VirtualKey.LeftWindows) || IsKeyDown(VirtualKey.RightWindows))
        {
            modifiers.Add(KeyChordModifier.Windows);
        }

        return modifiers;
    }

    private static bool IsKeyDown(VirtualKey key)
    {
        return (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
    }

    private static bool IsModifierVirtualKey(ushort vk)
    {
        return vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;
    }

    private readonly record struct KeycapPalette(
        Color CapFace,
        Color CapLip,
        Color CapBorder,
        Color CapText,
        Color ActiveCapFace,
        Color ActiveCapLip,
        Color ActiveCapBorder,
        Color PlaceholderCapFace,
        Color PlaceholderCapLip,
        Color PlaceholderCapBorder,
        Color PlusColor,
        Color SubtleText,
        Color AccentText,
        Color AccentDot,
        Color StatusPillBackground,
        Color StatusPillBorder,
        Color StatusPillActiveBackground,
        Color StatusPillActiveBorder);
}
