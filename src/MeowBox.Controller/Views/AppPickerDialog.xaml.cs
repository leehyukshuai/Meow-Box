using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Views;

public sealed partial class AppPickerDialog : ContentDialog
{
    private readonly IReadOnlyList<InstalledAppEntry> _allApps;

    public AppPickerDialog(IReadOnlyList<InstalledAppEntry> apps)
    {
        _allApps = apps;
        InitializeComponent();
        PrimaryButtonClick += OnPrimaryButtonClick;
        Opened += OnOpened;
        IsPrimaryButtonEnabled = false;

        FilteredApps = new ObservableCollection<InstalledAppEntry>(_allApps);
        AppsListView.ItemsSource = FilteredApps;
        LoadingInfoBar.Message = _allApps.Count == 0
            ? ResourceStringService.GetString("AppPicker.NoInstalledApps", "No installed apps were returned by Get-StartApps.")
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, ResourceStringService.GetString("AppPicker.FoundInstalledApps", "Found {0} installed apps."), _allApps.Count);
        LoadingInfoBar.Severity = _allApps.Count == 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
    }

    public ObservableCollection<InstalledAppEntry> FilteredApps { get; }

    public InstalledAppEntry? SelectedApp => AppsListView.SelectedItem as InstalledAppEntry;

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ApplyDialogButtonStyles();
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
            AppsListView.Height = Math.Clamp(XamlRoot.Size.Height - 320d, 170d, 350d);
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
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        IsPrimaryButtonEnabled = SelectedApp is not null;
    }

    private void OnAppsListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (SelectedApp is null || !IsInsideListViewItem(e.OriginalSource as DependencyObject))
        {
            return;
        }

        e.Handled = true;
        if (GetTemplateChild("PrimaryButton") is Button primaryButton && primaryButton.IsEnabled)
        {
            var peer = new ButtonAutomationPeer(primaryButton);
            if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoker)
            {
                invoker.Invoke();
            }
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

            if (current is ListView)
            {
                return false;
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
        }
    }

    private void ApplyDialogButtonStyles()
    {
        if (Application.Current.Resources["AccentButtonStyle"] is Style accentStyle && GetTemplateChild("PrimaryButton") is Button primaryButton)
        {
            primaryButton.Style = accentStyle;
        }

        if (Application.Current.Resources["SubtleButtonStyle"] is Style subtleStyle && GetTemplateChild("CloseButton") is Button closeButton)
        {
            closeButton.Style = subtleStyle;
        }
    }
}
