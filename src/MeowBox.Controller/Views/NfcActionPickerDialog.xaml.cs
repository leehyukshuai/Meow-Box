using System.Collections.ObjectModel;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace MeowBox.Controller.Views;

public sealed partial class NfcActionPickerDialog : ContentDialog
{
    private readonly ActionItem[] _actions;
    private readonly ObservableCollection<ActionItem> _visibleActions = [];
    private ActionItem? _selectedItem;
    private bool _isSyncingSelection;
    private bool _composing;

    public NfcActionPickerDialog(NfcTagScenarioKind current, bool canRestoreFactory = false)
    {
        var items = ActionItem.All.Select(item => item with { IsCurrent = item.Kind == current }).ToList();
        if (canRestoreFactory)
        {
            items.Add(ActionItem.RestoreFactory);
        }

        _actions = items.ToArray();
        InitializeComponent();
        ActionsListView.ItemsSource = _visibleActions;
        Opened += OnOpened;

        _selectedItem = _actions.FirstOrDefault(item => item.IsCurrent);
        FilterActions();
    }

    public NfcTagScenarioKind? SelectedAction { get; private set; }

    public bool RestoreFactoryRequested { get; private set; }

    public bool WasConfirmed { get; private set; }

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ApplyDialogChromeStyles();
        ApplyResponsiveSize();

        if (ActionsListView.SelectedItem is ActionItem selected)
        {
            ActionsListView.ScrollIntoView(selected);
        }

        SearchTextBox.Focus(FocusState.Programmatic);
    }

    private void ApplyResponsiveSize()
    {
        if (XamlRoot is null)
        {
            return;
        }

        if (XamlRoot.Size.Width > 0)
        {
            DialogRootGrid.Width = Math.Clamp(XamlRoot.Size.Width - 120d, 320d, 500d);
        }

        if (XamlRoot.Size.Height > 0)
        {
            ListViewportContainer.Height = Math.Clamp(XamlRoot.Size.Height - 280d, 220d, 350d);
        }
    }

    private void ApplyDialogChromeStyles()
    {
        if (GetTemplateChild("BackgroundElement") is Border background)
        {
            background.CornerRadius = new CornerRadius(12);
        }

        if (GetTemplateChild("PrimaryButton") is Button primaryButton)
        {
            primaryButton.CornerRadius = new CornerRadius(6);
        }

        if (Application.Current.Resources["SubtleButtonStyle"] is Style subtleStyle &&
            GetTemplateChild("CloseButton") is Button closeButton)
        {
            closeButton.Style = subtleStyle;
        }
    }

    private void OnSearchTextCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args) => _composing = true;

    private void OnSearchTextCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        _composing = false;
        FilterActions();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_composing)
        {
            FilterActions();
        }
    }

    private void FilterActions()
    {
        var query = SearchTextBox.Text.Trim();
        _isSyncingSelection = true;
        try
        {
            _visibleActions.Clear();
            foreach (var item in _actions.Where(item =>
                         query.Length == 0 ||
                         item.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                         item.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
            {
                _visibleActions.Add(item);
            }

            var restored = _selectedItem is not null
                ? _visibleActions.FirstOrDefault(item => item.SameTargetAs(_selectedItem))
                : null;
            ActionsListView.SelectedItem = restored;
            _selectedItem = restored;
            IsPrimaryButtonEnabled = _selectedItem is not null;
        }
        finally
        {
            _isSyncingSelection = false;
        }

        var hasItems = _visibleActions.Count > 0;
        ActionsListView.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        EmptyStatePanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_composing)
        {
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            if (_selectedItem is not null)
            {
                e.Handled = true;
                ConfirmItem(_selectedItem);
                return;
            }

            if (_visibleActions.Count > 0)
            {
                e.Handled = true;
                ConfirmItem(_visibleActions[0]);
                return;
            }
        }

        if (e.Key == VirtualKey.Down && _visibleActions.Count > 0)
        {
            e.Handled = true;
            var target = ActionsListView.SelectedItem as ActionItem ?? _visibleActions[0];
            ActionsListView.SelectedItem = target;
            ActionsListView.ScrollIntoView(target);
            if (ActionsListView.ContainerFromItem(target) is Control container)
            {
                container.Focus(FocusState.Keyboard);
            }
            else
            {
                ActionsListView.Focus(FocusState.Keyboard);
            }
        }
    }

    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && _selectedItem is not null)
        {
            e.Handled = true;
            ConfirmItem(_selectedItem);
        }
    }

    private void OnActionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection)
        {
            return;
        }

        _selectedItem = ActionsListView.SelectedItem as ActionItem;
        IsPrimaryButtonEnabled = _selectedItem is not null;
    }

    private void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!IsInsideListViewItem(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (ActionsListView.SelectedItem is ActionItem item)
        {
            e.Handled = true;
            ConfirmItem(item);
        }
    }

    private static bool IsInsideListViewItem(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ListViewItem)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_selectedItem is null)
        {
            args.Cancel = true;
            return;
        }

        ApplyConfirmedItem(_selectedItem);
    }

    private void ConfirmItem(ActionItem item)
    {
        ApplyConfirmedItem(item);
        Hide();
    }

    private void ApplyConfirmedItem(ActionItem item)
    {
        WasConfirmed = true;
        if (item.IsRestoreFactory)
        {
            RestoreFactoryRequested = true;
            SelectedAction = null;
        }
        else
        {
            RestoreFactoryRequested = false;
            SelectedAction = item.Kind;
        }
    }

    public sealed record ActionItem(
        NfcTagScenarioKind Kind,
        string IconGlyph,
        bool IsCurrent = false,
        bool IsRestoreFactory = false)
    {
        public string Label => IsRestoreFactory
            ? ResourceStringService.GetString("Nfc.Action.RestoreFactory.Title", "Restore factory default")
            : ResourceStringService.GetString($"Nfc.Action.{Kind}.Title", Kind.ToString());

        public string Description => IsRestoreFactory
            ? ResourceStringService.GetString("Nfc.Action.RestoreFactory.Description", "Restore the original content saved before your first write.")
            : ResourceStringService.GetString($"Nfc.Action.{Kind}.Description", string.Empty);

        public Visibility CurrentBadgeVisibility => IsCurrent ? Visibility.Visible : Visibility.Collapsed;

        public bool SameTargetAs(ActionItem other) =>
            IsRestoreFactory == other.IsRestoreFactory && (IsRestoreFactory || Kind == other.Kind);

        public static ActionItem RestoreFactory { get; } =
            new(NfcTagScenarioKind.XiaomiShare, "\uE777", IsCurrent: false, IsRestoreFactory: true);

        public static IReadOnlyList<ActionItem> All { get; } =
        [
            new(NfcTagScenarioKind.WebUrl, "\uE774"),
            new(NfcTagScenarioKind.Wifi, "\uE701"),
            new(NfcTagScenarioKind.Empty, "\uE7C3"),
            new(NfcTagScenarioKind.PhoneCall, "\uE717"),
            new(NfcTagScenarioKind.Email, "\uE715"),
            new(NfcTagScenarioKind.Sms, "\uE8BD"),
            new(NfcTagScenarioKind.ContactCard, "\uE77B"),
            new(NfcTagScenarioKind.TextNote, "\uE70B"),
            new(NfcTagScenarioKind.CustomUri, "\uE71B"),
            new(NfcTagScenarioKind.AndroidApp, "\uE71D")
        ];
    }
}
