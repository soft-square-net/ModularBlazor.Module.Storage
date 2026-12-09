using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Images;

/// <summary>An image's size in pixels.</summary>
public sealed record ImageSize(int Width, int Height);

/// <summary>Reads images and makes renditions of them (ImageSharp in Infrastructure).</summary>
public interface IImageRenderer
{
    /// <summary>The formats it can encode; a rendition in another one is not offered (404).</summary>
    IReadOnlyCollection<RenditionFormat> Formats { get; }

    /// <summary>The upright size (after the EXIF orientation), or null when the bytes are not an image it can read, or too large.</summary>
    Task<ImageSize?> MeasureAsync(Stream image, CancellationToken ct);

    /// <summary>
    /// Turns the image upright, cuts <paramref name="crop"/> out of it, scales that to the spec's size and encodes it;
    /// null when the bytes are not an image it can read, or too large.
    /// </summary>
    Task<byte[]?> RenderAsync(Stream image, PixelRect crop, RenditionSpec spec, CancellationToken ct);
}

/// <summary>The sizes a crop is offered at (all of them need no upscaling).</summary>
public sealed record ImageCropDto(string Name, double Ratio, IReadOnlyList<ImageSize> Sizes);

/// <summary>
/// What a caller needs to write an image's <c>srcset</c>, <c>width</c> and <c>height</c>: the upright size, the focal
/// point, the current <see cref="Version"/>, a readable <see cref="Slug"/>, the formats, and the sizes of the whole image
/// (crop "original") and of each crop. A rendition's URL is
/// <c>{Path}/{width}x{height}/{slug}.{webp|avif|jpg}?v={Version}</c>; <see cref="Path"/> is null when the file is not in
/// a public folder (no anonymous URL). <see cref="FileVersion"/> is the Storage version the info describes; asked for a
/// pinned version (<c>?fileVersion=3</c>), <see cref="Path"/> ends in <c>/v3</c>, so the URLs keep showing those bytes
/// after the file gets a new version, for as long as a hold pins it (<see cref="PinnedVersions"/>).
/// </summary>
public sealed record ImageInfo(
    Guid FileId,
    string Name,
    int Width,
    int Height,
    double FocalX,
    double FocalY,
    bool HasFocalPoint,
    string Version,
    string Slug,
    IReadOnlyList<string> Formats,
    string? Path,
    IReadOnlyList<ImageCropDto> Crops,
    int FileVersion = 0);

/// <summary>
/// A rendition to send: its bytes, or (when the URL's version is not the current one) the current URL's version.
/// <see cref="Unpinned"/>: the URL named a file version that is no longer pinned; go to the file's current URL (no
/// <c>/v{n}</c> segment) with <see cref="Version"/>.
/// </summary>
public sealed record RenditionResult(BlobContent? Content, string ContentType, string Version, bool Unpinned = false)
{
    public bool IsCurrent => Content is not null;
}

/// <summary>Which files can have renditions: the image types the renderer reads.</summary>
public static class RenditionSources
{
    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "image/gif", "image/webp", "image/bmp", "image/tiff"
    };

    public static bool Supports(string? contentType) => contentType is not null && Types.Contains(contentType);
}

/// <summary>
/// The shared steps: an image file's current version, its blob (clean), and the blob's upright size (measured once and
/// kept on the blob).
/// </summary>
public sealed class ImageSources(IStorageStore store, IBlobStores stores, IImageRenderer renderer, IOptions<StorageOptions> options)
{
    public sealed record Source(Item Item, FileVersion Version, Blob Blob, ImageSize Size)
    {
        public FocalPoint Focal => FocalPoint.Of(Item.FocalX, Item.FocalY);
        public string RenditionVersion => Renditions.Version(Item.Id, Version.BlobKey, Focal);
    }

    /// <summary>
    /// The image behind a file (its current version, or version <paramref name="fileVersion"/>), or NotFound (not an
    /// image, no such version, not clean, not readable, missing bytes).
    /// </summary>
    public async Task<Result<Source>> OpenAsync(Item item, CancellationToken ct, int? fileVersion = null)
    {
        var chosen = item.IsFolder ? null : fileVersion is { } number ? item.Versions.FirstOrDefault(v => v.Number == number) : item.Current;
        if (chosen is not { } version || !RenditionSources.Supports(version.ContentType))
            return Result<Source>.NotFound("Not an image.");
        if (item.IsWithdrawn(version.Number)) return Gone.Of<Source>(item.Name);
        var blob = (await store.BlobsAsync([version.BlobKey], ct)).FirstOrDefault();
        if (blob is null || blob.Scan != ScanStatus.Clean || blob.Thumbnail == ThumbnailState.Failed || version.Size > options.Value.ThumbnailMaxBytes)
            return Result<Source>.NotFound("Not an image that can be resized.");
        if (blob.RestoreRequired && !await store.HasReadableRestoreAsync(blob.Id, DateTimeOffset.UtcNow, ct)) return RestoreRequired.Of<Source>(item.Name);
        if (blob.Width is { } width && blob.Height is { } height) return new Source(item, version, blob, new ImageSize(width, height));

        var content = await stores.Get(blob.Location ?? "").OpenAsync(blob.Id, ct);
        if (content is null) return Result<Source>.NotFound("The file's content is missing from storage.");
        ImageSize? size;
        await using (var stream = content.Stream) size = await renderer.MeasureAsync(stream, ct);
        if (size is null) return Result<Source>.NotFound("Not an image that can be resized.");
        blob.Measured(size.Width, size.Height);
        await store.SaveAsync(ct);
        return new Source(item, version, blob, size);
    }

    public ImageInfo Info(Source source, string? path)
    {
        var (width, height) = (source.Size.Width, source.Size.Height);
        var crops = new List<ImageCropDto>
        {
            new("original", Math.Round((double)width / height, 4), Sizes(width, height, null))
        };
        crops.AddRange(Renditions.Crops.Select(c => new ImageCropDto(c.Name, Math.Round(c.Value, 4), Sizes(width, height, c))));
        var focal = source.Focal;
        return new ImageInfo(source.Item.Id, source.Item.Name, width, height, focal.X, focal.Y, source.Item.FocalX is not null,
            source.RenditionVersion, Renditions.SlugOfFile(source.Item.Name),
            renderer.Formats.Order().Select(Renditions.Extension).ToArray(), path, crops, source.Version.Number);
    }

    private static ImageSize[] Sizes(int width, int height, CropRatio? crop) =>
        Renditions.Sizes(width, height, crop).Select(s => new ImageSize(s.Width, s.Height)).ToArray();

    /// <summary>
    /// The anonymous address of a public file's renditions (under the module's <c>/api/storage</c>); with
    /// <paramref name="pinned"/>, of that version's (<c>.../v3</c>).
    /// </summary>
    public static string PublicPath(string tenantId, Guid fileId, int? pinned = null) =>
        $"/api/storage/public/{Uri.EscapeDataString(tenantId)}/{fileId}{(pinned is { } n ? "/" + PinnedVersions.Segment(n) : "")}";

    /// <summary>Whether a file is readable without signing in: in a public folder, nothing on the way deleted.</summary>
    public static bool IsPublic(IReadOnlyList<Item> chain) => !chain.Any(i => i.IsDeleted) && chain.Any(i => i.IsPublic);
}

/// <summary>
/// An image's sizes, focal point and rendition version, for the caller who may read it (the image editor, a signed-in
/// renderer). <paramref name="FileVersion"/>: that version instead of the current one (any version the caller may read);
/// its <see cref="ImageInfo.Path"/> is the pinned public path while a hold pins it, the file's own path when it is the
/// current version, and null otherwise (no anonymous URL shows those bytes).
/// </summary>
public sealed record GetImageInfoQuery(Guid Id, int? FileVersion = null) : IQuery<Result<ImageInfo>>;

public sealed class GetImageInfoHandler(ItemAccess access, ImageSources images, IStorageStore store, ITenantContext tenant)
    : IQueryHandler<GetImageInfoQuery, Result<ImageInfo>>
{
    public async ValueTask<Result<ImageInfo>> Handle(GetImageInfoQuery query, CancellationToken ct)
    {
        var reached = await access.ReachToReadAsync(query.Id, StorageRights.ListFolder, ct);
        if (!reached.IsSuccess) return reached.As<ImageInfo>();
        var item = reached.Value.Item;
        // Read only because the folder is public: what the anonymous image info shows (the current version, or one a hold pins).
        if (reached.Value.ByPublicFolder && query.FileVersion is { } asked && asked != item.CurrentVersion
            && !await PinnedVersions.ServableAsync(store, item, asked, ct))
            return Result<ImageInfo>.Forbidden(StorageMessages.Denied);
        var source = await images.OpenAsync(item, ct, query.FileVersion);
        if (!source.IsSuccess) return source.As<ImageInfo>();
        string? path = null;
        if (ImageSources.IsPublic(reached.Value.Chain))
        {
            var number = source.Value.Version.Number;
            if (query.FileVersion is null) path = ImageSources.PublicPath(tenant.Required.Id, query.Id);
            else if (await PinnedVersions.ServableAsync(store, item, number, ct)) path = ImageSources.PublicPath(tenant.Required.Id, query.Id, number);
        }
        return images.Info(source.Value, path);
    }
}

/// <summary>
/// The same for a file in a public folder, anonymous (for renderers of published pages). With
/// <paramref name="FileVersion"/>, that version while it may be read by number (<see cref="PinnedVersions"/>), its path
/// ending in <c>/v{n}</c>; a version nobody pins (any more) answers the current one, as a republish would.
/// </summary>
public sealed record GetPublicImageInfoQuery(Guid FileId, int? FileVersion = null) : IQuery<Result<ImageInfo>>;

public sealed class GetPublicImageInfoHandler(IStorageStore store, ImageSources images, ITenantContext tenant)
    : IQueryHandler<GetPublicImageInfoQuery, Result<ImageInfo>>
{
    public async ValueTask<Result<ImageInfo>> Handle(GetPublicImageInfoQuery query, CancellationToken ct)
    {
        var chain = await store.ChainAsync(query.FileId, ct);
        // Not found whether it is missing, private or deleted: a public URL tells nothing about private files.
        if (chain is null || !ImageSources.IsPublic(chain)) return Result<ImageInfo>.NotFound("Not found.");
        var item = chain[^1];
        // A withdrawn version is gone, not replaced by the current one.
        if (query.FileVersion is { } asked && item.Versions.Any(v => v.Number == asked) && item.IsWithdrawn(asked)) return Gone.Of<ImageInfo>(item.Name);
        int? pinned = query.FileVersion is { } number && await PinnedVersions.ServableAsync(store, item, number, ct) ? number : null;
        var source = await images.OpenAsync(item, ct, pinned);
        if (!source.IsSuccess) return Gone.Is(source) ? source.As<ImageInfo>() : Result<ImageInfo>.NotFound("Not found.");
        return images.Info(source.Value, ImageSources.PublicPath(tenant.Required.Id, query.FileId, pinned));
    }
}

/// <summary>
/// Sets an image's focal point (fractions of the upright image; both null: back to the centre). Needs Write attributes
/// on the file. Its renditions get a new version; the old ones are swept.
/// </summary>
public sealed record SetFocalPointCommand(Guid Id, double? X, double? Y) : ICommand<Result<ImageInfo>>;

public sealed class SetFocalPointHandler(ItemAccess access, ImageSources images, IStorageStore store, StorageCaller caller, ITenantContext tenant)
    : ICommandHandler<SetFocalPointCommand, Result<ImageInfo>>
{
    public async ValueTask<Result<ImageInfo>> Handle(SetFocalPointCommand command, CancellationToken ct)
    {
        var reached = await access.ReachAsync(command.Id, StorageRights.ListFolder | StorageRights.WriteAttributes, ct);
        if (!reached.IsSuccess) return reached.As<ImageInfo>();
        var item = reached.Value.Item;
        var source = await images.OpenAsync(item, ct);
        if (!source.IsSuccess) return Result<ImageInfo>.Invalid(new ValidationError("Only an image that can be resized has a focal point."));
        item.SetFocalPoint(command.X, command.Y, caller.UserId, caller.Now);
        await store.SaveAsync(ct);
        var path = ImageSources.IsPublic(reached.Value.Chain) ? ImageSources.PublicPath(tenant.Required.Id, command.Id) : null;
        return images.Info(source.Value with { Item = item }, path);
    }
}

/// <summary>
/// A rendition of a file in a public folder (anonymous): <paramref name="Width"/>×<paramref name="Height"/> must be one
/// the image offers (<see cref="Renditions.Resolve"/>), in a format the renderer encodes. When
/// <paramref name="Version"/> is the current one, the bytes (made and kept on first request); otherwise the current
/// version, for a redirect. <paramref name="FileVersion"/>: a pinned version's rendition (<c>/v{n}/</c> URLs): served
/// while that version may be read by number (<see cref="PinnedVersions"/>); otherwise the answer says to go to the
/// current URL (<see cref="RenditionResult.Unpinned"/>).
/// </summary>
public sealed record GetRenditionQuery(Guid FileId, int Width, int Height, RenditionFormat Format, string? Version, int? FileVersion = null)
    : IQuery<Result<RenditionResult>>;

public sealed class GetRenditionHandler(IStorageStore store, IBlobStores stores, ImageSources images, IImageRenderer renderer, TimeProvider clock,
    ILoggerFactory loggers) : IQueryHandler<GetRenditionQuery, Result<RenditionResult>>
{
    /// <summary>Renditions made at once by this replica; more wait (decoding a big image takes memory).</summary>
    private static readonly SemaphoreSlim Making = new(Math.Max(1, Environment.ProcessorCount / 2));

    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.Renditions");

    public async ValueTask<Result<RenditionResult>> Handle(GetRenditionQuery query, CancellationToken ct)
    {
        var chain = await store.ChainAsync(query.FileId, ct);
        if (chain is null || !ImageSources.IsPublic(chain) || !renderer.Formats.Contains(query.Format)) return Result<RenditionResult>.NotFound("Not found.");
        var item = chain[^1];
        // A withdrawn version is gone (410), never redirected to another one.
        if (query.FileVersion is { } asked && item.Versions.Any(v => v.Number == asked) && item.IsWithdrawn(asked)) return Gone.Of<RenditionResult>(item.Name);
        if (query.FileVersion is { } pinned && !await PinnedVersions.ServableAsync(store, item, pinned, ct))
        {
            // Nobody pins it (any more): the current version's URL, without the version segment.
            var current = await images.OpenAsync(item, ct);
            return current.IsSuccess
                ? new RenditionResult(null, Renditions.ContentType(query.Format), current.Value.RenditionVersion, Unpinned: true)
                : Gone.Is(current) ? current.As<RenditionResult>() : Result<RenditionResult>.NotFound("Not found.");
        }
        var opened = await images.OpenAsync(item, ct, query.FileVersion);
        if (!opened.IsSuccess) return Gone.Is(opened) ? opened.As<RenditionResult>() : Result<RenditionResult>.NotFound("Not found.");
        var source = opened.Value;
        var spec = Renditions.Resolve(source.Size.Width, source.Size.Height, query.Width, query.Height, query.Format);
        if (spec is null) return Result<RenditionResult>.NotFound("This image has no rendition of that size.");

        var version = source.RenditionVersion;
        var contentType = Renditions.ContentType(spec.Format);
        if (query.Version != version) return new RenditionResult(null, contentType, version);

        var key = Renditions.Key(source.Version.BlobKey, version, spec);
        var location = source.Blob.Location ?? "";
        var blobStore = stores.Get(location);
        if (await store.RenditionAsync(key, ct) is not null && await blobStore.OpenAsync(key, ct) is { } kept)
            return new RenditionResult(kept, contentType, version);

        byte[]? bytes;
        await Making.WaitAsync(ct);
        try
        {
            var content = await blobStore.OpenAsync(source.Blob.Id, ct);
            if (content is null) return Result<RenditionResult>.NotFound("Not found.");
            await using var stream = content.Stream;
            bytes = await renderer.RenderAsync(stream, Renditions.CropRect(source.Size.Width, source.Size.Height, spec.Crop, source.Focal), spec, ct);
        }
        finally
        {
            Making.Release();
        }
        if (bytes is null) return Result<RenditionResult>.NotFound("Not found.");

        // Kept for the next request; served from memory now. Two replicas making the same one write the same bytes.
        try
        {
            await BlobWrites.PutAsync(blobStore, key, contentType, bytes, ct);
            await store.TryAddRenditionAsync(Rendition.Create(key, source.Item.Id, version, location, bytes.Length, clock.GetUtcNow()), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "Storage: could not keep the rendition {Rendition}; it is made again on the next request.", key);
        }
        return new RenditionResult(new BlobContent(new MemoryStream(bytes, writable: false), bytes.Length), contentType, version);
    }
}

/// <summary>
/// Deletes kept renditions nobody can ask for any more: their file is gone, in the recycle bin, or has new bytes or a
/// new focal point (another version). Checks the renditions checked longest ago, a batch at a time (the sweeper).
/// Returns how many it deleted.
/// </summary>
public sealed class RenditionSweeper(IStorageStore store, IBlobStores stores, TimeProvider clock, ILoggerFactory loggers)
{
    public const int Batch = 200;
    /// <summary>A rendition is checked again after this long.</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromHours(1);

    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.Renditions");

    public async Task<int> SweepAsync(CancellationToken ct, int maxBatches = 1)
    {
        var deleted = 0;
        var now = clock.GetUtcNow();
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var renditions = await store.RenditionsToCheckAsync(now - Recheck, Batch, ct);
            if (renditions.Count == 0) break;
            var ids = renditions.Select(r => r.ItemId).Distinct().ToArray();
            var items = (await store.ItemsAsync(ids, ct)).ToDictionary(i => i.Id);
            var holds = (await store.HoldsOfAsync(ids, ct)).ToLookup(h => h.ItemId);
            // The versions in use: the current one, and those a hold pins for public pages (PinnedVersions).
            // A withdrawn version's renditions are never in use.
            var inUse = items.Values.Where(i => !i.IsDeleted).ToDictionary(i => i.Id, i => PinnedVersions.Servable(i, holds[i.Id])
                .Where(n => !i.IsWithdrawn(n))
                .Select(n => i.Versions.First(v => v.Number == n))
                .Select(v => Renditions.Version(i.Id, v.BlobKey, FocalPoint.Of(i.FocalX, i.FocalY)))
                .ToHashSet(StringComparer.Ordinal));
            foreach (var rendition in renditions)
            {
                if (inUse.TryGetValue(rendition.ItemId, out var versions) && versions.Contains(rendition.Version))
                {
                    rendition.Checked(now);
                    continue;
                }
                try
                {
                    await stores.Get(rendition.Location ?? "").DeleteAsync(rendition.Id, ct);
                    store.Remove(rendition);
                    deleted++;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogWarning(e, "Storage: could not delete the rendition {Rendition}; the next sweep tries again.", rendition.Id);
                    rendition.Checked(now);
                }
            }
            await store.SaveAsync(ct);
            if (renditions.Count < Batch) break;
        }
        return deleted;
    }
}
