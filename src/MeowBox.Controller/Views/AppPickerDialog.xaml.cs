using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MeowBox.Core.Services;
using Windows.System;

namespace MeowBox.Controller.Views;

public sealed partial class AppPickerDialog : ContentDialog
{
    private readonly IReadOnlyList<InstalledAppEntry> _allApps;
    private bool _isImeComposing;

    public AppPickerDialog(IReadOnlyList<InstalledAppEntry> apps)
    {
        _allApps = apps;
        InitializeComponent();
        // Single-click selection closes the dialog immediately, so hide any primary button populated via x:Uid.
        PrimaryButtonText = string.Empty;
        Opened += OnOpened;

        SingleClickHintText.Text = ResourceStringService.GetString(
            "AppPicker.SingleClickHint",
            "Click an app to apply immediately");
        EmptyStateTitleText.Text = ResourceStringService.GetString(
            "AppPicker.NoInstalledApps",
            "No matching installed apps");

        FilteredApps = new ObservableCollection<InstalledAppEntry>(_allApps);
        AppsListView.ItemsSource = FilteredApps;
        UpdateCountAndEmptyState(isFiltered: false);
    }

    public ObservableCollection<InstalledAppEntry> FilteredApps { get; }

    public InstalledAppEntry? SelectedApp { get; private set; }

    public bool WasConfirmed { get; private set; }

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ApplyDialogChromeStyles();
        ApplyResponsiveSize();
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
            AppsListView.Height = Math.Clamp(XamlRoot.Size.Height - 300d, 170d, 360d);
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchTextBox.Text.Trim();
        FilteredApps.Clear();

        foreach (var app in _allApps.Where(app => string.IsNullOrWhiteSpace(query) || app.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            FilteredApps.Add(app);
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

        if (e.Key == VirtualKey.Enter && FilteredApps.Count > 0)
        {
            e.Handled = true;
            ConfirmApp(FilteredApps[0]);
            return;
        }

        if (e.Key == VirtualKey.Down && FilteredApps.Count > 0)
        {
            e.Handled = true;
            var firstItem = FilteredApps[0];
            AppsListView.ScrollIntoView(firstItem);
            if (AppsListView.ContainerFromItem(firstItem) is Control container)
            {
                container.Focus(FocusState.Keyboard);
            }
            else
            {
                AppsListView.Focus(FocusState.Keyboard);
            }
        }
    }

    private void OnAppItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is InstalledAppEntry app)
        {
            ConfirmApp(app);
        }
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

        if (Application.Current.Resources["SubtleButtonStyle"] is Style subtleStyle &&
            GetTemplateChild("CloseButton") is Button closeButton)
        {
            closeButton.Style = subtleStyle;
        }
    }
}
