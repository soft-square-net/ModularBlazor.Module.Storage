using soft.square.net.WebApi.Contracts.Files;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using System.Security.Cryptography;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Ingest;

/// <summary>
/// Keeps a picture another module fetched on its own (<see cref="IFileIngestor"/>): no browser upload, no signed-in caller. The file
/// lands in the public folder <c>Imported files / {owner} / {folder}</c> of the shared files, made by "ingest:{owner}", so the
/// owner's pictures can be served anonymously (<see cref="ImageSources.PublicPath"/>) and only a file made this way can be deleted this way.
/// <para>
/// Only pictures are taken (JPEG, PNG, WebP, AVIF, checked from the bytes, never from the stated type), at most
/// <see cref="StorageOptions.IngestMaxBytes"/> each, and never past the tenant's quota. Everything the upload path does after the
/// bytes arrive (virus scan, thumbnail) happens here too.
/// </para>
/// </summary>
public sealed class StorageFileIngestor(IStorageStore store, IBlobStores stores, ITenantContext tenant, TimeProvider clock,
    Microsoft.Extensions.Options.IOptions<StorageOptions> options, IFileScanner scanner, IStorageWork work, Purger purger) : IFileIngestor
{
    public const string RootFolderName = "Imported files";
    public const string AuthorPrefix = "ingest:";

    public async Task<StoredFile> StoreAsync(FileIngestRequest request, CancellationToken ct)
    {
        var settings = options.Value;
        var bytes = await ReadAsync(request.Content, settings.IngestMaxBytes, ct);
        var type = Sniff(bytes) ?? throw new FileIngestRejectedException("Only JPEG, PNG, WebP and AVIF pictures are kept.");

        var by = AuthorPrefix + request.Owner;
        var now = clock.GetUtcNow();
        var tenantId = tenant.Required.Id;
        var folder = await FolderAsync(request, by, now, ct);
        var chain = await store.ChainAsync(folder.Id, ct) ?? throw new InvalidOperationException("The ingest folder vanished.");

        var (placement, placementId) = await FolderPlacements.ResolveAsync(store, settings, tenantId, chain, ct);
        if (placement.Limit is { } quota)
        {
            var usage = await store.UsageAsync(ct);
            if (usage.Used + usage.Pending + bytes.Length > quota) throw new FileIngestRejectedException(StorageMessages.QuotaExceeded(quota));
        }

        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var name = await FreeNames.FindAsync(store, folder.Id, ItemNames.Require(request.FileName), numberIfTaken: true,
            (n, i) => ItemNames.Numbered(n, i, isFolder: false), ct) ?? throw new FileIngestRejectedException("The file name is taken.");

        var key = Blob.NewKey(tenantId, now);
        var location = BlobLocations.Of(placement);
        await BlobWrites.PutAsync(stores.Get(location), key, type, bytes, ct);

        var scan = scanner.Enabled ? ScanStatus.Pending : ScanStatus.Clean;
        var thumbnail = Thumbnails.Supports(type, bytes.Length, settings);
        var version = FileVersion.Create(key, bytes.Length, type, by, now);
        var file = Item.CreateFile(folder, name, by, version, now, scan);
        store.Add(file);
        store.Add(Blob.Create(key, location, bytes.Length, now, scan == ScanStatus.Pending, thumbnail, sha, placementId));
        await store.SaveAsync(ct);
        if (scan == ScanStatus.Pending || thumbnail) work.Notify(tenantId);

        return new StoredFile(file.Id.ToString(), ImageSources.PublicPath(tenantId, file.Id) + "/" + Uri.EscapeDataString(name), bytes.Length, sha);
    }

    public async Task DeleteAsync(string assetId, CancellationToken ct)
    {
        if (!Guid.TryParse(assetId, out var id)) return; // not ours: another ingestor's id
        var item = (await store.ItemsAsync([id], ct)).FirstOrDefault();
        if (item is null || item.IsFolder || item.CreatedBy is not { } by || !by.StartsWith(AuthorPrefix, StringComparison.Ordinal)) return;
        if (!item.IsDeleted)
        {
            item.Delete(by, clock.GetUtcNow());
            await store.SaveAsync(ct);
        }
        await purger.PurgeAsync(item, by, ct);
        await purger.DeleteUnusedBlobsAsync(ct);
    }

    /// <summary>Imported files / {owner} / {folder segments}: made when missing; the owner's folder is public.</summary>
    private async Task<Item> FolderAsync(FileIngestRequest request, string by, DateTimeOffset now, CancellationToken ct)
    {
        var root = await store.EnsureAsync(c => store.TopFolderAsync(FolderRole.Root, c),
            () => Item.CreateTop(tenant.Required.Id, FolderRole.Root, "Files", [], now), ct);
        var parent = await ChildAsync(root, RootFolderName, by, now, isPublic: false, ct);
        parent = await ChildAsync(parent, request.Owner, by, now, isPublic: true, ct);
        foreach (var segment in (request.Folder ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            parent = await ChildAsync(parent, segment, by, now, isPublic: false, ct);
        return parent;
    }

    private async Task<Item> ChildAsync(Item parent, string name, string by, DateTimeOffset now, bool isPublic, CancellationToken ct)
    {
        name = ItemNames.Require(name);
        var folder = await store.EnsureAsync(
            async c => await store.ChildByNameAsync(parent.Id, name, c) is { IsFolder: true } found ? found : null,
            () => Item.CreateFolder(parent, name, by, now), ct);
        if (isPublic && !folder.IsPublic)
        {
            folder.SetPublic(true, by, now);
            await store.SaveAsync(ct);
        }
        return folder;
    }

    private static async Task<byte[]> ReadAsync(Stream content, long max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) throw new FileIngestRejectedException($"The file is bigger than {max / (1024 * 1024):N0} MB.");
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) throw new FileIngestRejectedException("The file is empty.");
        return buffer.ToArray();
    }

    /// <summary>The picture type the first bytes say, or null.</summary>
    public static string? Sniff(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8) && (b.Slice(8, 4).SequenceEqual("avif"u8) || b.Slice(8, 4).SequenceEqual("avis"u8))) return "image/avif";
        return null;
    }
}
