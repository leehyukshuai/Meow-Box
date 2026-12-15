using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MeowBox.Controller.Services;

internal static class ThemeResourceHelper
{
    public static ElementTheme ResolveTheme(FrameworkElement? element = null)
    {
        if (element is not null && element.ActualTheme != ElementTheme.Default)
        {
            return element.ActualTheme;
        }

        return App.ThemeService.GetResolvedTheme();
    }

    public static Color GetColor(ElementTheme theme, string key, Color fallback = default)
    {
        var themeKey = theme == ElementTheme.Light ? "Light" : "Dark";
        if (TryGetFromThemeDictionary(themeKey, key, out var value))
        {
            if (value is Color color)
            {
                return color;
            }

            if (value is SolidColorBrush brush)
            {
                return brush.Color;
            }
        }

        if (Application.Current?.Resources is { } resources &&
            resources.TryGetValue(key, out var rootValue))
        {
            if (rootValue is Color rootColor)
            {
                return rootColor;
            }

            if (rootValue is SolidColorBrush rootBrush)
            {
                return rootBrush.Color;
            }
        }

        return fallback;
    }

    public static SolidColorBrush GetBrush(ElementTheme theme, string key, Color fallback = default)
    {
        return new SolidColorBrush(GetColor(theme, key, fallback));
    }

    public static string GetHexColor(ElementTheme theme, string key, string fallback = "#000000")
    {
        var color = GetColor(theme, key, Colors.Transparent);
        if (color.A == 0 && color.R == 0 && color.G == 0 && color.B == 0)
        {
            return fallback;
        }

        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    public static Color WithAlpha(Color color, byte alpha)
    {
        return ColorHelper.FromArgb(alpha, color.R, color.G, color.B);
    }

    private static bool TryGetFromThemeDictionary(string themeKey, string resourceKey, out object? value)
    {
        var appResources = Application.Current?.Resources;
        if (appResources is null)
        {
            value = null;
            return false;
        }

        if (TryFindInDictionaryTree(appResources, themeKey, resourceKey, out value))
        {
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryFindInDictionaryTree(
        ResourceDictionary dictionary,
        string themeKey,
        string resourceKey,
        out object? value)
    {
        for (var i = dictionary.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            if (TryFindInDictionaryTree(dictionary.MergedDictionaries[i], themeKey, resourceKey, out value))
            {
                return true;
            }
        }

        if (dictionary.ThemeDictionaries.TryGetValue(themeKey, out var themeDictObj) &&
            themeDictObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(resourceKey, out value))
        {
            return true;
        }

        value = null;
        return false;
    }
}
