using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MeowBox.Core.Services;
using Windows.System;

namespace MeowBox.Controller.Views;

public sealed partial class AppPickerDialog : ContentDialog
{
    private readonly IReadOnlyList<InstalledAppEntry> _allApps;
    private string? _selectedAppId;
    private bool _isSyncingSelection;
    private bool _isImeComposing;

    public AppPickerDialog(IReadOnlyList<InstalledAppEntry> apps, string? initialTarget = null)
    {
        _allApps = apps;
        InitializeComponent();
        PrimaryButtonText = ResourceStringService.GetString("Dialog.Confirm", "Confirm");
        CloseButtonText = ResourceStringService.GetString("Dialog.Cancel", "Cancel");
        Opened += OnOpened;

        EmptyStateTitleText.Text = ResourceStringService.GetString(
            "AppPicker.NoInstalledApps",
            "No matching installed apps");

        FilteredApps = new ObservableCollection<InstalledAppEntry>(_allApps);
        AppsListView.ItemsSource = FilteredApps;

        if (!string.IsNullOrWhiteSpace(initialTarget))
        {
            var match = _allApps.FirstOrDefault(app =>
                string.Equals(app.LaunchTarget, initialTarget, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(app.AppId, initialTarget, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                _selectedAppId = match.AppId;
                _isSyncingSelection = true;
                try
                {
                    AppsListView.SelectedItem = match;
                    SelectedApp = match;
                }
                finally
                {
                    _isSyncingSelection = false;
                }
            }
        }

        IsPrimaryButtonEnabled = SelectedApp is not null;
        UpdateCountAndEmptyState(isFiltered: false);
    }

    public ObservableCollection<InstalledAppEntry> FilteredApps { get; }

    public InstalledAppEntry? SelectedApp { get; private set; }

    public bool WasConfirmed { get; private set; }

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ApplyDialogChromeStyles();
        ApplyResponsiveSize();

        if (AppsListView.SelectedItem is InstalledAppEntry selected)
        {
            AppsListView.ScrollIntoView(selected);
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
            // Keep viewport container height strictly fixed so filtering/empty-state never jumps the dialog height.
            ListViewportContainer.Height = Math.Clamp(XamlRoot.Size.Height - 280d, 220d, 350d);
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchTextBox.Text.Trim();
        _isSyncingSelection = true;
        try
        {
            FilteredApps.Clear();
            foreach (var app in _allApps.Where(app =>
                         string.IsNullOrWhiteSpace(query) ||
                         app.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                FilteredApps.Add(app);
            }

            InstalledAppEntry? restored = null;
            if (!string.IsNullOrWhiteSpace(_selectedAppId))
            {
                restored = FilteredApps.FirstOrDefault(app =>
                    string.Equals(app.AppId, _selectedAppId, StringComparison.OrdinalIgnoreCase));
            }

            AppsListView.SelectedItem = restored;
            SelectedApp = restored;
            IsPrimaryButtonEnabled = SelectedApp is not null;
        }
        finally
        {
            _isSyncingSelection = false;
        }

        UpdateCountAndEmptyState(isFiltered: !string.IsNullOrWhiteSpace(query));
    }

    private void UpdateCountAndEmptyState(bool isFiltered)
    {
        AppCountText.Text = isFiltered
            ? string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("ActionPicker.FilteredCountFormat", "{0} / {1}"),
                FilteredApps.Count,
                _allApps.Count)
            : string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("AppPicker.TotalCountFormat", "{0} apps"),
                _allApps.Count);

        var hasItems = FilteredApps.Count > 0;
        AppsListView.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        EmptyStatePanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSearchTextCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args)
    {
        _isImeComposing = true;
    }

    private void OnSearchTextCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        _isImeComposing = false;
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isImeComposing)
        {
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            if (SelectedApp is not null)
            {
                e.Handled = true;
                ConfirmApp(SelectedApp);
                return;
            }

            if (FilteredApps.Count > 0)
            {
                e.Handled = true;
                ConfirmApp(FilteredApps[0]);
                return;
            }
        }

        if (e.Key == VirtualKey.Down && FilteredApps.Count > 0)
        {
            e.Handled = true;
            var target = AppsListView.SelectedItem as InstalledAppEntry ?? FilteredApps[0];
            AppsListView.SelectedItem = target;
            AppsListView.ScrollIntoView(target);
            if (AppsListView.ContainerFromItem(target) is Control container)
            {
                container.Focus(FocusState.Keyboard);
            }
            else
            {
                AppsListView.Focus(FocusState.Keyboard);
            }
        }
    }

    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && SelectedApp is not null)
        {
            e.Handled = true;
            ConfirmApp(SelectedApp);
        }
    }

    private void OnAppSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection)
        {
            return;
        }

        if (AppsListView.SelectedItem is InstalledAppEntry app)
        {
            _selectedAppId = app.AppId;
            SelectedApp = app;
            IsPrimaryButtonEnabled = true;
        }
        else
        {
            SelectedApp = null;
            IsPrimaryButtonEnabled = false;
        }
    }

    private void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!IsInsideListViewItem(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (AppsListView.SelectedItem is InstalledAppEntry app)
        {
            e.Handled = true;
            ConfirmApp(app);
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
        if (SelectedApp is null)
        {
            args.Cancel = true;
            return;
        }

        WasConfirmed = true;
    }

    private void ConfirmApp(InstalledAppEntry app)
    {
        SelectedApp = app;
        WasConfirmed = true;
        Hide();
    }

    private void ApplyDialogChromeStyles()
    {
        if (GetTemplateChild("BackgroundElement") is Border backgroundElement)
        {
            backgroundElement.CornerRadius = new CornerRadius(12);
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
}
