using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MeowBox.Controller.Services;
using MeowBox.Controller.ViewModels;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Views;

public sealed partial class MappingsPage : Page
{
    private const double CompactListThresholdDip = 880d;
    private const double CompactListWidthDip = 260d;
    private const double RegularListWidthDip = 300d;
    private const string PeekCatLightFill = "#465972";
    private const string PeekCatDarkFill = "#CBD4E0";
    private const double PeekCatLightOpacity = 0.24;
    private const double PeekCatDarkOpacity = 0.30;

    private MappingDefinitionViewModel? _subscribedMapping;
    private ActionDefinitionViewModel? _subscribedAction;
    private bool _isSyncingSelection;
    private string _baselineTarget = string.Empty;
    private string _baselineArguments = string.Empty;

    public MeowBoxController Controller => App.Controller;

    public MappingsPage()
    {
        InitializeComponent();
        DataContext = Controller;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Controller.PropertyChanged += OnControllerPropertyChanged;
        Controller.MappingItems.CollectionChanged += OnMappingItemsCollectionChanged;
        App.ThemeService.ResolvedThemeChanged += OnResolvedThemeChanged;
        HandleSelectedMappingChanged();
        UpdateResponsiveColumnWidth(ActualWidth);
        UpdatePeekCatArtSource();
        UpdateEmptyStates();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ShortcutRecorder.CancelRecording();
        FlushTextEditsIfChanged();
        Controller.FlushPendingSaves();
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        Controller.MappingItems.CollectionChanged -= OnMappingItemsCollectionChanged;
        App.ThemeService.ResolvedThemeChanged -= OnResolvedThemeChanged;
        UnsubscribeFromSelectedMapping();
    }

    private void OnResolvedThemeChanged(object? sender, ElementTheme e)
    {
        UpdatePeekCatArtSource();
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveColumnWidth(e.NewSize.Width);
    }

    private void UpdateResponsiveColumnWidth(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var targetWidth = width < CompactListThresholdDip
            ? CompactListWidthDip
            : RegularListWidthDip;

        if (Math.Abs(MappingsListColumn.Width.Value - targetWidth) > 0.5d)
        {
            MappingsListColumn.Width = new GridLength(targetWidth);
        }
    }

    private void HandleSelectedMappingChanged()
    {
        ShortcutRecorder.CancelRecording();
        SubscribeToSelectedMapping();
        SyncToggleFromSelectedMapping();
        CaptureTextBaselines();
        UpdateEmptyStates();
    }

    private void SubscribeToSelectedMapping()
    {
        var mapping = Controller.SelectedMapping;
        if (ReferenceEquals(mapping, _subscribedMapping))
        {
            return;
        }

        UnsubscribeFromSelectedMapping();
        _subscribedMapping = mapping;
        _subscribedAction = mapping?.Action;

        if (_subscribedMapping is not null)
        {
            _subscribedMapping.PropertyChanged += OnSelectedMappingPropertyChanged;
        }

        if (_subscribedAction is not null)
        {
            _subscribedAction.PropertyChanged += OnSelectedMappingActionChanged;
        }
    }

    private void UnsubscribeFromSelectedMapping()
    {
        if (_subscribedMapping is not null)
        {
            _subscribedMapping.PropertyChanged -= OnSelectedMappingPropertyChanged;
            _subscribedMapping = null;
        }

        if (_subscribedAction is not null)
        {
            _subscribedAction.PropertyChanged -= OnSelectedMappingActionChanged;
            _subscribedAction = null;
        }
    }

    private void SyncToggleFromSelectedMapping()
    {
        _isSyncingSelection = true;
        try
        {
            MappingEnabledToggleSwitch.IsOn = Controller.SelectedMapping?.Enabled ?? false;
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }

    private void CaptureTextBaselines()
    {
        _baselineTarget = Controller.SelectedMapping?.Action.Target ?? string.Empty;
        _baselineArguments = Controller.SelectedMapping?.Action.Arguments ?? string.Empty;
    }

    private void OnSelectedMappingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MappingDefinitionViewModel.Enabled))
        {
            SyncToggleFromSelectedMapping();
        }
    }

    private void OnSelectedMappingActionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isSyncingSelection || Controller.IsReloadingConfiguration)
        {
            return;
        }

        if (e.PropertyName is nameof(ActionDefinitionViewModel.PrimaryKey) or
            nameof(ActionDefinitionViewModel.PrimaryKeyGroup) or
            nameof(ActionDefinitionViewModel.ModifierSelectionSignature))
        {
            TrySaveMappingAsync();
        }
    }

    private async void OnPickInstalledAppClick(object sender, RoutedEventArgs e)
    {
        var apps = await Controller.GetInstalledAppsAsync();
        var target = await ActionEditorDialogService.PickInstalledAppTargetAsync(Content.XamlRoot, apps);
        if (!string.IsNullOrWhiteSpace(target) && Controller.SelectedMapping is not null)
        {
            Controller.SelectedMapping.Action.Target = target;
            CaptureTextBaselines();
            TrySaveMappingAsync();
        }
    }

    private async void OnBrowseExecutableClick(object sender, RoutedEventArgs e)
    {
        var path = await ActionEditorDialogService.PickLaunchPathAsync([".exe", ".lnk", ".bat", "*"]);
        if (!string.IsNullOrWhiteSpace(path) && Controller.SelectedMapping is not null)
        {
            Controller.SelectedMapping.Action.Target = path;
            CaptureTextBaselines();
            TrySaveMappingAsync();
        }
    }

    private async void OnChooseActionClick(object sender, RoutedEventArgs e)
    {
        if (Controller.SelectedMapping is null)
        {
            return;
        }

        var actionType = await ActionEditorDialogService.PickActionTypeAsync(Content.XamlRoot, Controller.SelectedMapping.Action.Type);
        if (string.IsNullOrWhiteSpace(actionType))
        {
            return;
        }

        Controller.SetSelectedActionType(actionType);
        SyncToggleFromSelectedMapping();
        CaptureTextBaselines();
        TrySaveMappingAsync();
    }

    private void OnClearActionClick(object sender, RoutedEventArgs e)
    {
        if (Controller.SelectedMapping is null)
        {
            return;
        }

        Controller.ClearSelectedMappingAction();
        SyncToggleFromSelectedMapping();
        CaptureTextBaselines();
        TrySaveMappingAsync();
    }

    private void OnMappingEditorLostFocus(object sender, RoutedEventArgs e)
    {
        FlushTextEditsIfChanged();
    }

    private void FlushTextEditsIfChanged()
    {
        if (_isSyncingSelection || Controller.IsReloadingConfiguration || Controller.SelectedMapping is null)
        {
            return;
        }

        var currentTarget = Controller.SelectedMapping.Action.Target ?? string.Empty;
        var currentArguments = Controller.SelectedMapping.Action.Arguments ?? string.Empty;
        if (string.Equals(currentTarget, _baselineTarget, StringComparison.Ordinal) &&
            string.Equals(currentArguments, _baselineArguments, StringComparison.Ordinal))
        {
            return;
        }

        _baselineTarget = currentTarget;
        _baselineArguments = currentArguments;
        TrySaveMappingAsync();
    }

    private void OnMappingEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingSelection || Controller.IsReloadingConfiguration || Controller.SelectedMapping is null)
        {
            return;
        }

        var desired = MappingEnabledToggleSwitch.IsOn;
        if (Controller.SelectedMapping.Enabled == desired)
        {
            return;
        }

        Controller.SelectedMapping.Enabled = desired;
        TrySaveMappingAsync();
    }

    private async void TrySaveMappingAsync()
    {
        if (_isSyncingSelection || Controller.IsReloadingConfiguration || Controller.SelectedMapping is null)
        {
            return;
        }

        try
        {
            Controller.ScheduleSaveSelectedMapping();
        }
        catch (Exception exception)
        {
            await ActionEditorDialogService.ShowMessageAsync(
                Content.XamlRoot,
                ResourceStringService.GetString("Mappings.Messages.SaveFailed.Title", "Could not save mapping"),
                exception.Message);
        }
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MeowBoxController.SelectedMapping))
        {
            if (DispatcherQueue.HasThreadAccess)
            {
                HandleSelectedMappingChanged();
            }
            else
            {
                DispatcherQueue.TryEnqueue(HandleSelectedMappingChanged);
            }
        }
        else if (e.PropertyName == nameof(MeowBoxController.ShowEasterEggs))
        {
            DispatcherQueue.TryEnqueue(UpdatePeekCatVisibility);
        }
    }

    private void OnMappingItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(UpdateEmptyStates);
    }

    private void UpdateEmptyStates()
    {
        var hasMappings = Controller.MappingItems.Count > 0;
        var hasSelection = Controller.SelectedMapping is not null;

        MappingsListView.Visibility = hasMappings ? Visibility.Visible : Visibility.Collapsed;
        MappingsEmptyStatePanel.Visibility = hasMappings ? Visibility.Collapsed : Visibility.Visible;
        MappingDetailsContentPanel.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        MappingDetailsEmptyStatePanel.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
        UpdatePeekCatVisibility();
    }

    private async void UpdatePeekCatArtSource()
    {
        UpdatePeekCatVisibility();
        var theme = App.ThemeService.GetResolvedTheme();
        var fill = theme == ElementTheme.Light
            ? PeekCatLightFill
            : PeekCatDarkFill;

        MappingsPeekCatCanvas.Opacity = theme == ElementTheme.Light
            ? PeekCatLightOpacity
            : PeekCatDarkOpacity;

        var source = await SvgAssetTintService.CreateTintedImageSourceAsync("cat-peek.svg", fill);
        if (App.ThemeService.GetResolvedTheme() == theme)
        {
            MappingsPeekCatImage.Source = source;
        }
    }

    private void UpdatePeekCatVisibility()
    {
        MappingsPeekCatCanvas.Visibility = Controller.ShowEasterEggs && Controller.MappingItems.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }
}
