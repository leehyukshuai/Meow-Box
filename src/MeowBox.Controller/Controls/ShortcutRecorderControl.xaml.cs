using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MeowBox.Controller.ViewModels;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Windows.System;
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

    private bool _isRecording;
    private string? _statusOverride;

    public ShortcutRecorderControl()
    {
        InitializeComponent();
        AutomationProperties.SetAutomationId(RecordButton, RecordButtonAutomationId);
        UpdateVisualState();
        Unloaded += OnUnloaded;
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

    public void CancelRecording()
    {
        if (!_isRecording && string.IsNullOrEmpty(_statusOverride))
        {
            return;
        }

        _isRecording = false;
        _statusOverride = null;
        UpdateVisualState();
    }

    private static void OnActionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ShortcutRecorderControl control)
        {
            control.CancelRecording();
        }
    }

    private static void OnRecordButtonAutomationIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ShortcutRecorderControl control && e.NewValue is string id && !string.IsNullOrWhiteSpace(id))
        {
            AutomationProperties.SetAutomationId(control.RecordButton, id);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CancelRecording();
    }

    private void OnRecordButtonClick(object sender, RoutedEventArgs e)
    {
        if (_isRecording)
        {
            CancelRecording();
            return;
        }

        _isRecording = true;
        _statusOverride = null;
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

        // Pure modifier press: never commit an isolated modifier; show live held modifiers instead.
        if (IsModifierVirtualKey(vk))
        {
            var preview = StandardKeyCatalog.BuildKeyChordText(null, modifiers);
            _statusOverride = string.IsNullOrWhiteSpace(preview)
                ? null
                : preview + " + ...";
            UpdateVisualState();
            return;
        }

        var option = StandardKeyCatalog.GetOptionByVirtualKey(vk);
        if (option is null)
        {
            _statusOverride = ResourceStringService.GetString(
                "ShortcutRecorder.UnsupportedKey",
                "Key not supported — try another key or Esc to cancel");
            UpdateVisualState();
            return;
        }

        _isRecording = false;
        _statusOverride = null;
        UpdateVisualState();

        if (Action is not null)
        {
            Action.ApplyKeyChord(option.Key, modifiers);
            ShortcutRecorded?.Invoke(this, EventArgs.Empty);
        }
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
            var modifiers = GetPressedModifiers();
            var preview = StandardKeyCatalog.BuildKeyChordText(null, modifiers);
            _statusOverride = string.IsNullOrWhiteSpace(preview) ? null : preview + " + ...";
            UpdateVisualState();
        }
    }

    private void UpdateVisualState()
    {
        var label = _isRecording
            ? (_statusOverride ?? ResourceStringService.GetString("ShortcutRecorder.Listening", "Press a shortcut, Esc to cancel"))
            : ResourceStringService.GetString("ShortcutRecorder.Record", "Record shortcut");

        RecordButtonLabel.Text = label;
        RecordButtonIcon.Glyph = "\uE765";
        AutomationProperties.SetName(RecordButton, label);

        if (_isRecording &&
            Application.Current?.Resources is { } resources &&
            resources.ContainsKey("AppPickerSelectedBackgroundBrush") &&
            resources["AppPickerSelectedBackgroundBrush"] is Microsoft.UI.Xaml.Media.Brush bg &&
            resources.ContainsKey("AppPickerSelectedBorderBrush") &&
            resources["AppPickerSelectedBorderBrush"] is Microsoft.UI.Xaml.Media.Brush border)
        {
            RecordButton.Background = bg;
            RecordButton.BorderBrush = border;
        }
        else
        {
            RecordButton.ClearValue(Control.BackgroundProperty);
            RecordButton.ClearValue(Control.BorderBrushProperty);
        }

        RecorderHintText.Text = ResourceStringService.GetString(
            "ShortcutRecorder.Hint",
            "Press a key combination directly, or adjust modifiers and primary key below (for Win+H, etc.).");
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
}
