using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.Processing;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Processing;

/// <summary>
/// Renditions with ImageSharp: the image is turned upright from its EXIF orientation, the crop is cut, the result is
/// scaled (Lanczos) to the exact size and encoded as WebP or JPEG (on white, which has no transparency). Metadata is
/// dropped (no EXIF, no GPS in published images). ImageSharp has no AVIF encoder, so AVIF is not offered.
/// Images over <see cref="ImageSharpThumbnailer.MaxPixels"/> are not decoded.
/// </summary>
internal sealed class ImageSharpRenderer : IImageRenderer
{
    public IReadOnlyCollection<RenditionFormat> Formats { get; } = [RenditionFormat.Webp, RenditionFormat.Jpeg];

    public async Task<ImageSize?> MeasureAsync(Stream image, CancellationToken ct)
    {
        await using var buffer = await SeekableAsync(image, ct);
        var input = buffer ?? image;
        try
        {
            var info = await Image.IdentifyAsync(input, ct);
            if ((long)info.Width * info.Height > ImageSharpThumbnailer.MaxPixels) return null;
            return Turned(info.Metadata.ExifProfile) ? new ImageSize(info.Height, info.Width) : new ImageSize(info.Width, info.Height);
        }
        catch (Exception e) when (IsNotAnImage(e))
        {
            return null;
        }
    }

    public async Task<byte[]?> RenderAsync(Stream image, PixelRect crop, RenditionSpec spec, CancellationToken ct)
    {
        if (!Formats.Contains(spec.Format)) throw new NotSupportedException($"{spec.Format} is not offered.");
        await using var buffer = await SeekableAsync(image, ct);
        var input = buffer ?? image;
        try
        {
            var info = await Image.IdentifyAsync(input, ct);
            if ((long)info.Width * info.Height > ImageSharpThumbnailer.MaxPixels) return null;
            input.Position = 0;

            using var picture = await Image.LoadAsync(new DecoderOptions(), input, ct);
            picture.Mutate(x =>
            {
                x.AutoOrient();
                var size = x.GetCurrentSize();
                var area = Rectangle.Intersect(new Rectangle(crop.X, crop.Y, crop.Width, crop.Height), new Rectangle(0, 0, size.Width, size.Height));
                if (area.Width > 0 && area.Height > 0 && area.Size != size) x.Crop(area);
                x.Resize(new ResizeOptions { Size = new Size(spec.Width, spec.Height), Mode = ResizeMode.Stretch, Sampler = KnownResamplers.Lanczos3 });
                if (spec.Format == RenditionFormat.Jpeg) x.BackgroundColor(Color.White);
            });

            picture.Metadata.ExifProfile = null; // no camera, no GPS in published images
            picture.Metadata.XmpProfile = null;
            picture.Metadata.IptcProfile = null;
            foreach (var frame in picture.Frames) frame.Metadata.ExifProfile = null;

            using var output = new MemoryStream();
            IImageEncoder encoder = spec.Format == RenditionFormat.Webp
                ? new WebpEncoder { Quality = 80, SkipMetadata = true }
                : new JpegEncoder { Quality = 82, SkipMetadata = true };
            await picture.SaveAsync(output, encoder, ct);
            return output.ToArray();
        }
        catch (Exception e) when (IsNotAnImage(e))
        {
            return null;
        }
    }

    /// <summary>ImageSharp reads the header, then decodes: both need to seek, which S3 streams cannot. Null: already seekable.</summary>
    private static async Task<MemoryStream?> SeekableAsync(Stream image, CancellationToken ct)
    {
        if (image.CanSeek) return null;
        var buffer = new MemoryStream();
        await image.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        return buffer;
    }

    /// <summary>Orientations 5 to 8 turn the picture a quarter: its upright width is the stored height.</summary>
    private static bool Turned(ExifProfile? exif) =>
        exif is not null && exif.TryGetValue(ExifTag.Orientation, out var orientation) && orientation.Value is >= 5 and <= 8;

    private static bool IsNotAnImage(Exception e) =>
        e is ImageFormatException or UnknownImageFormatException or InvalidImageContentException or NotSupportedException;
}
