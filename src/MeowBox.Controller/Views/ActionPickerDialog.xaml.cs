using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Windows.System;

namespace MeowBox.Controller.Views;

public sealed partial class ActionPickerDialog : ContentDialog
{
    private static readonly string[] PrimaryGroupOrder =
    {
        ActionTag.Keyboard,
        ActionTag.Audio,
        ActionTag.Media,
        ActionTag.Display,
        ActionTag.System,
        ActionTag.Application
    };

    private readonly IReadOnlyList<ActionOption> _allActions = ActionCatalog.All;
    private readonly List<ActionTagOption> _categoryOptions;
    private readonly List<ToggleButton> _categoryChips = new();
    private readonly List<ActionPickerItem> _visibleItems = new();
    private readonly string? _initialActionType;
    private string _selectedCategoryKey = ActionTag.All;
    private bool _isUpdatingChips;
    private bool _isImeComposing;

    public ActionPickerDialog(string? selectedActionType)
    {
        _initialActionType = selectedActionType;
        _categoryOptions = new List<ActionTagOption>(ActionCatalog.TagOptions);

        InitializeComponent();
        // Single-click selection closes the dialog immediately, so hide any primary button populated via x:Uid.
        PrimaryButtonText = string.Empty;
        Opened += OnOpened;

        ApplyLocalizedStaticText();
        BuildCategoryChips();
        RefreshActions();
    }

    public ActionOption? SelectedAction { get; private set; }

    public bool WasConfirmed { get; private set; }

    private void ApplyLocalizedStaticText()
    {
        SearchTextBox.PlaceholderText = ResourceStringService.GetString(
            "ActionPicker.SearchPlaceholder",
            "Search actions (volume, brightness, screenshot, app...)");
        EmptyStateTitleText.Text = ResourceStringService.GetString(
            "ActionPicker.EmptyTitle",
            "No matching actions");
        EmptyStateBodyText.Text = ResourceStringService.GetString(
            "ActionPicker.EmptyBody",
            "Try a different keyword or switch back to All categories.");
        SingleClickHintText.Text = ResourceStringService.GetString(
            "ActionPicker.DoubleClickHint",
            "Click an action to apply immediately");
    }

    private void BuildCategoryChips()
    {
        CategoryChipsPanel.Children.Clear();
        _categoryChips.Clear();

        var chipStyle = Resources["CategoryChipToggleStyle"] as Style;
        foreach (var category in _categoryOptions)
        {
            var chip = new ToggleButton
            {
                Content = category.Label,
                Tag = category.Key,
                IsChecked = string.Equals(category.Key, _selectedCategoryKey, StringComparison.OrdinalIgnoreCase),
                Style = chipStyle
            };
            chip.Click += OnCategoryChipClick;
            _categoryChips.Add(chip);
            CategoryChipsPanel.Children.Add(chip);
        }
    }

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ApplyDialogChromeStyles();
        ApplyResponsiveSize();

        var currentItem = _visibleItems.FirstOrDefault(item => item.IsCurrent);
        if (currentItem is not null)
        {
            ActionsListView.ScrollIntoView(currentItem);
        }

        SearchTextBox.Focus(FocusState.Programmatic);
    }

    private void ApplyResponsiveSize()
    {
        if (XamlRoot is null)
        {
            return;
        }

        var availableWidth = XamlRoot.Size.Width;
        var availableHeight = XamlRoot.Size.Height;
        if (availableWidth > 0)
        {
            DialogRootGrid.Width = Math.Clamp(availableWidth - 120d, 320d, 500d);
        }

        if (availableHeight > 0)
        {
            ActionsListView.Height = Math.Clamp(availableHeight - 300d, 170d, 360d);
        }
    }

    private void OnCategoryChipClick(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingChips || sender is not ToggleButton clicked || clicked.Tag is not string categoryKey)
        {
            return;
        }

        _isUpdatingChips = true;
        try
        {
            _selectedCategoryKey = categoryKey;
            foreach (var chip in _categoryChips)
            {
                chip.IsChecked = ReferenceEquals(chip, clicked);
            }
        }
        finally
        {
            _isUpdatingChips = false;
        }

        RefreshActions();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshActions();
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

        if (e.Key == VirtualKey.Enter && _visibleItems.Count > 0)
        {
            e.Handled = true;
            ConfirmAction(_visibleItems[0].Option);
            return;
        }

        if (e.Key == VirtualKey.Down && _visibleItems.Count > 0)
        {
            e.Handled = true;
            var firstItem = _visibleItems[0];
            ActionsListView.ScrollIntoView(firstItem);
            if (ActionsListView.ContainerFromItem(firstItem) is Control container)
            {
                container.Focus(FocusState.Keyboard);
            }
            else
            {
                ActionsListView.Focus(FocusState.Keyboard);
            }
        }
    }

    private void OnActionItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ActionPickerItem item)
        {
            ConfirmAction(item.Option);
        }
    }

    private void ConfirmAction(ActionOption option)
    {
        SelectedAction = option;
        WasConfirmed = true;
        Hide();
    }

    private void RefreshActions()
    {
        var query = SearchTextBox.Text?.Trim() ?? string.Empty;
        var isAllCategory = string.Equals(_selectedCategoryKey, ActionTag.All, StringComparison.OrdinalIgnoreCase);

        var matched = new List<ActionOption>();
        foreach (var action in _allActions)
        {
            if (!ActionCatalog.MatchesTag(action, _selectedCategoryKey))
            {
                continue;
            }

            if (!MatchesQuery(action, query))
            {
                continue;
            }

            matched.Add(action);
        }

        var isLight = RequestedTheme == ElementTheme.Light ||
                      (RequestedTheme == ElementTheme.Default && App.ThemeService.GetResolvedTheme() == ElementTheme.Light);
        var currentBadgeText = ResourceStringService.GetString("ActionPicker.CurrentBadge", "Current");
        var defaultCardBg = new SolidColorBrush(isLight
            ? Microsoft.UI.ColorHelper.FromArgb(255, 255, 255, 255)
            : Microsoft.UI.ColorHelper.FromArgb(255, 36, 46, 63));
        var defaultCardBorder = new SolidColorBrush(isLight
            ? Microsoft.UI.ColorHelper.FromArgb(255, 214, 224, 236)
            : Microsoft.UI.ColorHelper.FromArgb(255, 50, 65, 86));
        var currentCardBg = new SolidColorBrush(isLight
            ? Microsoft.UI.ColorHelper.FromArgb(255, 232, 244, 254)
            : Microsoft.UI.ColorHelper.FromArgb(255, 26, 48, 70));
        var currentCardBorder = ResolveBrush("ActionPickerSelectedBorderBrush") ?? defaultCardBorder;
        var defaultIconBg = ResolveBrush("ShellInfoSoftBrush");
        var currentIconBg = ResolveBrush("ListIconBackgroundBrush") ?? defaultIconBg;
        var defaultIconFg = ResolveBrush("TextFillColorPrimaryBrush");
        var currentIconFg = ResolveBrush("ListIconForegroundBrush") ?? defaultIconFg;

        var groups = new List<ActionPickerGroup>();
        _visibleItems.Clear();

        if (isAllCategory)
        {
            var buckets = new Dictionary<string, List<ActionPickerItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var groupKey in PrimaryGroupOrder)
            {
                buckets[groupKey] = new List<ActionPickerItem>();
            }

            foreach (var action in matched)
            {
                var item = CreatePickerItem(
                    action,
                    currentBadgeText,
                    defaultCardBg,
                    defaultCardBorder,
                    currentCardBg,
                    currentCardBorder,
                    defaultIconBg,
                    currentIconBg,
                    defaultIconFg,
                    currentIconFg);
                var groupKey = ResolvePrimaryGroupKey(action);
                if (!buckets.TryGetValue(groupKey, out var bucket))
                {
                    bucket = buckets[ActionTag.System];
                }

                bucket.Add(item);
                _visibleItems.Add(item);
            }

            foreach (var groupKey in PrimaryGroupOrder)
            {
                var bucket = buckets[groupKey];
                if (bucket.Count > 0)
                {
                    groups.Add(new ActionPickerGroup(groupKey, ActionCatalog.GetTagLabel(groupKey), bucket));
                }
            }
        }
        else if (matched.Count > 0)
        {
            var items = new List<ActionPickerItem>(matched.Count);
            foreach (var action in matched)
            {
                var item = CreatePickerItem(
                    action,
                    currentBadgeText,
                    defaultCardBg,
                    defaultCardBorder,
                    currentCardBg,
                    currentCardBorder,
                    defaultIconBg,
                    currentIconBg,
                    defaultIconFg,
                    currentIconFg);
                items.Add(item);
                _visibleItems.Add(item);
            }

            groups.Add(new ActionPickerGroup(_selectedCategoryKey, ActionCatalog.GetTagLabel(_selectedCategoryKey), items));
        }

        GroupedActionsSource.Source = groups;

        var hasResults = _visibleItems.Count > 0;
        ActionsListView.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        EmptyStatePanel.Visibility = hasResults ? Visibility.Collapsed : Visibility.Visible;

        ActionCountText.Text = _visibleItems.Count == _allActions.Count
            ? string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("ActionPicker.CountFormat", "{0} actions"),
                _allActions.Count)
            : string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("ActionPicker.FilteredCountFormat", "{0} / {1}"),
                _visibleItems.Count,
                _allActions.Count);
    }

    private ActionPickerItem CreatePickerItem(
        ActionOption action,
        string currentBadgeText,
        Brush? defaultCardBg,
        Brush? defaultCardBorder,
        Brush? currentCardBg,
        Brush? currentCardBorder,
        Brush? defaultIconBg,
        Brush? currentIconBg,
        Brush? defaultIconFg,
        Brush? currentIconFg)
    {
        var isCurrent = !string.IsNullOrWhiteSpace(_initialActionType) &&
                        string.Equals(action.Key, _initialActionType, StringComparison.OrdinalIgnoreCase);

        return new ActionPickerItem(
            action,
            isCurrent,
            currentBadgeText,
            isCurrent ? currentCardBg : defaultCardBg,
            isCurrent ? currentCardBorder : defaultCardBorder,
            isCurrent ? currentIconBg : defaultIconBg,
            isCurrent ? currentIconFg : defaultIconFg);
    }

    private static bool MatchesQuery(ActionOption action, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        if (action.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            action.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            action.TagsText.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var groupLabel = ActionCatalog.GetTagLabel(ResolvePrimaryGroupKey(action));
        return groupLabel.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolvePrimaryGroupKey(ActionOption action)
    {
        if (action.Tags.Contains(ActionTag.Keyboard, StringComparer.OrdinalIgnoreCase))
        {
            return ActionTag.Keyboard;
        }

        if (action.Tags.Contains(ActionTag.Audio, StringComparer.OrdinalIgnoreCase))
        {
            return ActionTag.Audio;
        }

        if (action.Tags.Contains(ActionTag.Media, StringComparer.OrdinalIgnoreCase))
        {
            return ActionTag.Media;
        }

        if (action.Tags.Contains(ActionTag.Display, StringComparer.OrdinalIgnoreCase))
        {
            return ActionTag.Display;
        }

        if (action.Tags.Contains(ActionTag.Application, StringComparer.OrdinalIgnoreCase))
        {
            return ActionTag.Application;
        }

        return ActionTag.System;
    }

    private static Brush? ResolveBrush(string resourceKey)
    {
        return Application.Current?.Resources is { } resources &&
               resources.TryGetValue(resourceKey, out var value) &&
               value is Brush brush
            ? brush
            : null;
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

    public sealed class ActionPickerGroup
    {
        public ActionPickerGroup(string key, string title, List<ActionPickerItem> items)
        {
            Key = key;
            Title = title;
            Items = items;
        }

        public string Key { get; }

        public string Title { get; }

        public string CountText => Items.Count.ToString(CultureInfo.CurrentCulture);

        public List<ActionPickerItem> Items { get; }
    }

    public sealed class ActionPickerItem
    {
        public ActionPickerItem(
            ActionOption option,
            bool isCurrent,
            string currentBadgeText,
            Brush? cardBackground,
            Brush? cardBorderBrush,
            Brush? iconBadgeBackground,
            Brush? iconForeground)
        {
            Option = option;
            IsCurrent = isCurrent;
            CurrentBadgeText = currentBadgeText;
            CardBackground = cardBackground;
            CardBorderBrush = cardBorderBrush;
            IconBadgeBackground = iconBadgeBackground;
            IconForeground = iconForeground;
        }

        public ActionOption Option { get; }

        public bool IsCurrent { get; }

        public string Label => Option.Label;

        public string Description => Option.Description;

        public string IconGlyph => Option.IconGlyph;

        public string CurrentBadgeText { get; }

        public Visibility CurrentBadgeVisibility => IsCurrent ? Visibility.Visible : Visibility.Collapsed;

        public Brush? CardBackground { get; }

        public Brush? CardBorderBrush { get; }

        public Brush? IconBadgeBackground { get; }

        public Brush? IconForeground { get; }
    }
}
