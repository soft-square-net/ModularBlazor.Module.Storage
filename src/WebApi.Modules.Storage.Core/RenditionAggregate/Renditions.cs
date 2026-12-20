using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;

/// <summary>The formats a rendition is encoded in (the URL's extension: <c>webp</c>, <c>avif</c>, <c>jpg</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RenditionFormat>))]
public enum RenditionFormat
{
    Webp,
    Avif,
    Jpeg
}

/// <summary>
/// The point of an image that every crop keeps in view, as fractions of the upright image's width and height
/// (0,0 the top left corner, 1,1 the bottom right). Images without one use the centre.
/// </summary>
public readonly record struct FocalPoint(double X, double Y)
{
    public static readonly FocalPoint Center = new(0.5, 0.5);

    /// <summary>The stored point, or the centre when the image has none.</summary>
    public static FocalPoint Of(double? x, double? y) => x is { } fx && y is { } fy ? new FocalPoint(fx, fy) : Center;

    /// <summary>Rounded to 0.1 %, which is what is stored and hashed.</summary>
    public static double Round(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);
}

/// <summary>A crop's aspect ratio. Its name is how callers and the info endpoint refer to it.</summary>
public sealed record CropRatio(string Name, int Width, int Height)
{
    public double Value => (double)Width / Height;

    /// <summary>The height of a rendition of this ratio at <paramref name="width"/> pixels.</summary>
    public int HeightAt(int width) => (int)Math.Round(width * (double)Height / Width, MidpointRounding.AwayFromZero);
}

/// <summary>What one rendition is: a size, a format, and the crop (null: the whole image, at its own ratio).</summary>
public sealed record RenditionSpec(int Width, int Height, RenditionFormat Format, CropRatio? Crop);

/// <summary>A rectangle of the upright source image, in pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>
/// The rules of image renditions: the fixed widths and crops, which sizes an image offers, where a crop is cut around
/// the focal point, the version that names the file's current bytes and focal point, readable names and the store keys.
/// </summary>
public static class Renditions
{
    /// <summary>The widths offered (srcset steps, plus 1200 for the 1200×630 social card).</summary>
    public static readonly IReadOnlyList<int> Widths = [320, 640, 960, 1200, 1280, 1920];

    /// <summary>
    /// The heights offered besides the widths, for a place that is sized by its height: the width follows from the crop's
    /// ratio (or the image's own).
    /// </summary>
    public static readonly IReadOnlyList<int> Heights = [180, 360, 720, 1080];

    /// <summary>
    /// The crops: 16:9, 4:3 and 1:1 (Article rich results), 1.91:1 (social cards; 40:21, so 1200 px gives 630), 3:4 (Web
    /// Story posters), and 3:2, 21:9 and 9:16 (the other ratios content can be shown at).
    /// </summary>
    public static readonly IReadOnlyList<CropRatio> Crops =
    [
        new("16:9", 16, 9), new("4:3", 4, 3), new("1:1", 1, 1), new("1.91:1", 40, 21), new("3:4", 3, 4),
        new("3:2", 3, 2), new("21:9", 21, 9), new("9:16", 9, 16)
    ];

    /// <summary>The length of <see cref="Version"/>: 12 hex digits.</summary>
    public const int VersionLength = 12;
    public const int MaxSlugLength = 80;
    public const string DefaultSlug = "image";

    public static string Extension(RenditionFormat format) => format switch
    {
        RenditionFormat.Webp => "webp",
        RenditionFormat.Avif => "avif",
        _ => "jpg"
    };

    public static string ContentType(RenditionFormat format) => format switch
    {
        RenditionFormat.Webp => "image/webp",
        RenditionFormat.Avif => "image/avif",
        _ => "image/jpeg"
    };

    /// <summary>The format of a URL's extension (<c>webp</c>, <c>avif</c>, <c>jpg</c> or <c>jpeg</c>, any case).</summary>
    public static bool TryParseExtension(string? extension, out RenditionFormat format)
    {
        switch (extension?.ToLowerInvariant())
        {
            case "webp": format = RenditionFormat.Webp; return true;
            case "avif": format = RenditionFormat.Avif; return true;
            case "jpg" or "jpeg": format = RenditionFormat.Jpeg; return true;
            default: format = default; return false;
        }
    }

    /// <summary>The source's height at <paramref name="width"/> pixels, keeping its own ratio.</summary>
    public static int OwnHeightAt(int width, int sourceWidth, int sourceHeight) =>
        (int)Math.Round(width * (double)sourceHeight / sourceWidth, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The widest a crop can be cut from the source (the source's width, or its height times the ratio when the source
    /// is narrower than the ratio); null: the whole image.
    /// </summary>
    public static double MaxWidth(int sourceWidth, int sourceHeight, CropRatio? crop) =>
        crop is null ? sourceWidth : Math.Min(sourceWidth, sourceHeight * crop.Value);

    /// <summary>
    /// The sizes offered for a crop (null: the whole image), narrowest first, none needing upscaling: one per offered
    /// width, and one per offered height whose width is not already there (a <c>srcset</c> names each width once).
    /// </summary>
    public static IReadOnlyList<(int Width, int Height)> Sizes(int sourceWidth, int sourceHeight, CropRatio? crop)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return [];
        var max = MaxWidth(sourceWidth, sourceHeight, crop);
        var sizes = Widths.Where(w => w <= max + 0.5)
            .Select(w => (Width: w, Height: crop is null ? OwnHeightAt(w, sourceWidth, sourceHeight) : crop.HeightAt(w)))
            .Where(s => s.Height >= 1)
            .ToList();
        var ratio = crop?.Value ?? (double)sourceWidth / sourceHeight;
        foreach (var height in Heights.Where(h => h <= sourceHeight))
        {
            var width = (int)Math.Round(height * ratio, MidpointRounding.AwayFromZero);
            if (width >= 1 && width <= max + 0.5 && !sizes.Any(s => s.Width == width)) sizes.Add((width, height));
        }
        return [.. sizes.OrderBy(s => s.Width)];
    }

    /// <summary>
    /// What a <c>{width}x{height}</c> asks of this source: the whole image at its own ratio, or one of the crops; null
    /// when the pair is not one of the <see cref="Sizes"/> of either.
    /// </summary>
    public static RenditionSpec? Resolve(int sourceWidth, int sourceHeight, int width, int height, RenditionFormat format)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;
        if (Sizes(sourceWidth, sourceHeight, null).Contains((width, height))) return new RenditionSpec(width, height, format, null);
        foreach (var crop in Crops)
            if (Sizes(sourceWidth, sourceHeight, crop).Contains((width, height)))
                return new RenditionSpec(width, height, format, crop);
        return null;
    }

    /// <summary>
    /// The part of the upright source a crop takes: as large as the ratio allows, centred on the focal point, moved back
    /// inside the image where the point is near an edge. Without a crop, the whole image.
    /// </summary>
    public static PixelRect CropRect(int sourceWidth, int sourceHeight, CropRatio? crop, FocalPoint focal)
    {
        if (crop is null) return new PixelRect(0, 0, sourceWidth, sourceHeight);
        var width = (int)Math.Min(sourceWidth, Math.Round(sourceHeight * crop.Value, MidpointRounding.AwayFromZero));
        var height = (int)Math.Min(sourceHeight, Math.Round(width / crop.Value, MidpointRounding.AwayFromZero));
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var x = (int)Math.Round(Math.Clamp(focal.X, 0, 1) * sourceWidth - width / 2.0, MidpointRounding.AwayFromZero);
        var y = (int)Math.Round(Math.Clamp(focal.Y, 0, 1) * sourceHeight - height / 2.0, MidpointRounding.AwayFromZero);
        return new PixelRect(Math.Clamp(x, 0, sourceWidth - width), Math.Clamp(y, 0, sourceHeight - height), width, height);
    }

    /// <summary>
    /// The version of a file's renditions: 12 hex digits of a SHA-256 of the file, its current bytes and its focal point.
    /// A new version of the file or a new focal point gives a new one, so a rendition URL never changes what it shows.
    /// </summary>
    public static string Version(Guid itemId, string blobKey, FocalPoint focal)
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"{itemId:N}|{blobKey}|{FocalPoint.Round(focal.X):0.000}|{FocalPoint.Round(focal.Y):0.000}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..VersionLength];
    }

    /// <summary>Whether a string is shaped like a <see cref="Version"/>.</summary>
    public static bool IsVersion(string? value) =>
        value is { Length: VersionLength } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>
    /// A readable name for URLs (<c>cairo-metro-line-4</c>, <c>مترو-القاهرة</c>): lower case letters and digits of any
    /// script, words joined by hyphens, at most <see cref="MaxSlugLength"/> characters; "image" when nothing is left.
    /// </summary>
    public static string Slug(string? text)
    {
        var builder = new StringBuilder();
        var hyphen = false;
        foreach (var c in (text ?? "").Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                if (hyphen && builder.Length > 0) builder.Append('-');
                hyphen = false;
                builder.Append(char.ToLowerInvariant(c));
            }
            else hyphen = true;
            if (builder.Length >= MaxSlugLength) break;
        }
        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? DefaultSlug : slug;
    }

    /// <summary>A file's slug: its name without the extension.</summary>
    public static string SlugOfFile(string fileName) => Slug(System.IO.Path.GetFileNameWithoutExtension(fileName));

    /// <summary>
    /// Whether a URL's name part can be served: what <see cref="Slug"/> could make (letters, digits, marks and single
    /// hyphens, at most <see cref="MaxSlugLength"/>). Any such name works: the caller may choose it (from the alt text,
    /// the caption); only the file id, size, format and version decide the bytes.
    /// </summary>
    public static bool IsSlug(string? value) => value is { Length: > 0 and <= MaxSlugLength } && Slug(value) == value;

    /// <summary>
    /// Where a rendition is kept in the blob's store, next to the blob: <c>{blob}.r{version}.{w}x{h}.{ext}</c>.
    /// </summary>
    public static string Key(string blobKey, string version, RenditionSpec spec) =>
        string.Create(CultureInfo.InvariantCulture, $"{blobKey}.r{version}.{spec.Width}x{spec.Height}.{Extension(spec.Format)}");
}
