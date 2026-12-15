using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace MeowBox.Controller.Services;

internal static class SvgAssetTintService
{
    private const string TintMarker = "data-meow-tint=\"cat\"";
    private static readonly Dictionary<string, string> RawSvgCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(string FileName, string FillColor), SvgImageSource> SourceCache = new();
    private static readonly object RawSvgSync = new();

    public static async Task<SvgImageSource> CreateTintedImageSourceAsync(string fileName, string fillColor)
    {
        var cacheKey = (fileName.ToLowerInvariant(), fillColor.ToUpperInvariant());
        if (SourceCache.TryGetValue(cacheKey, out var cachedSource))
        {
            return cachedSource;
        }

        string rawSvg;
        lock (RawSvgSync)
        {
            RawSvgCache.TryGetValue(fileName, out rawSvg!);
        }

        if (rawSvg is null)
        {
            rawSvg = await File.ReadAllTextAsync(GetAssetPath(fileName));
            lock (RawSvgSync)
            {
                RawSvgCache[fileName] = rawSvg;
            }
        }

        var svg = ApplyFill(rawSvg, fillColor);
        var source = new SvgImageSource();

        using var stream = new InMemoryRandomAccessStream();
        using (var output = stream.GetOutputStreamAt(0))
        {
            using var writer = new DataWriter(output)
            {
                UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8
            };
            writer.WriteString(svg);
            await writer.StoreAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        await source.SetSourceAsync(stream);
        SourceCache[cacheKey] = source;
        return source;
    }

    private static string GetAssetPath(string fileName)
    {
        return Path.Combine(AppContext.BaseDirectory, "assets", "ui", fileName);
    }

    private static string ApplyFill(string svg, string fillColor)
    {
        var markerIndex = svg.IndexOf(TintMarker, StringComparison.Ordinal);
        if (markerIndex >= 0)
        {
            return ApplyFillToTag(svg, markerIndex, fillColor);
        }

        var rootIndex = svg.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
        return rootIndex >= 0
            ? ApplyFillToTag(svg, rootIndex, fillColor)
            : svg;
    }

    private static string ApplyFillToTag(string svg, int indexInTag, string fillColor)
    {
        var tagStart = svg.LastIndexOf('<', indexInTag);
        var tagEnd = svg.IndexOf('>', indexInTag);
        if (tagStart < 0 || tagEnd < 0)
        {
            return svg;
        }

        var tag = svg[tagStart..(tagEnd + 1)];
        var updatedTag = ReplaceColorAttribute(tag, "fill=\"", fillColor, insertIfMissing: true);
        updatedTag = ReplaceColorAttribute(updatedTag, "stroke=\"", fillColor, insertIfMissing: false);
        return svg[..tagStart] + updatedTag + svg[(tagEnd + 1)..];
    }

    private static string ReplaceColorAttribute(string tag, string attributePrefix, string color, bool insertIfMissing)
    {
        var attrIndex = tag.IndexOf(attributePrefix, StringComparison.OrdinalIgnoreCase);
        if (attrIndex < 0)
        {
            return insertIfMissing
                ? tag.Insert(tag.Length - 1, $" {attributePrefix}{color}\"")
                : tag;
        }

        var valueStart = attrIndex + attributePrefix.Length;
        var valueEnd = tag.IndexOf('"', valueStart);
        if (valueEnd < 0)
        {
            return tag;
        }

        var existingValue = tag[valueStart..valueEnd];
        if (string.Equals(existingValue, "none", StringComparison.OrdinalIgnoreCase))
        {
            return tag;
        }

        return tag[..valueStart] + color + tag[valueEnd..];
    }
}
