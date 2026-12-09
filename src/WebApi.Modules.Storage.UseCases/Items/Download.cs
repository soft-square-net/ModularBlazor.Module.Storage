using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Items;

/// <summary>A file's bytes to send, with what the response needs.</summary>
public sealed record FileContent(Stream Stream, long Length, string FileName, string ContentType, DateTimeOffset LastModified, string ETag);

/// <summary>
/// Download a file (Read data), the current version or an older one, streamed by the module with ranges. For the
/// browser (an &lt;img&gt;, a video, a PDF viewer, a plain link) <see cref="GetDownloadLinkQuery"/> is better: it needs no
/// access token and, on S3, does not pass through the API.
/// </summary>
public sealed record GetFileContentQuery(Guid Id, int? Version) : IQuery<Result<FileContent>>;

public sealed class GetFileContentHandler(ItemAccess access, IStorageStore store, IBlobStores stores) : IQueryHandler<GetFileContentQuery, Result<FileContent>>
{
    public async ValueTask<Result<FileContent>> Handle(GetFileContentQuery query, CancellationToken ct)
    {
        var version = await FileVersions.ReachAsync(access, query.Id, query.Version, ct);
        if (!version.IsSuccess) return version.As<FileContent>();
        var (item, v) = version.Value;
        var safe = await FileVersions.SafeAsync(store, item, v, ct);
        if (!safe.IsSuccess) return safe.As<FileContent>();
        var content = await stores.Get(await FileVersions.LocationAsync(store, v, ct)).OpenAsync(v.BlobKey, ct);
        if (content is null) return Result<FileContent>.NotFound("The file's content is missing from storage.");
        return new FileContent(content.Stream, content.Length, item.Name, v.ContentType, v.CreatedAt, $"\"{item.Id:N}-{v.Number}\"");
    }
}

/// <summary>
/// A short-lived link to download (or, with <see cref="Inline"/>, show) a file: presigned by S3, or signed by the module. The
/// access lists decide, as for the bytes; a caller that manages the lifecycle (<c>storage.lifecycle</c>, or a Storage admin) or holds <c>storage.archive-read</c> needs
/// no list entry, as for an export ticket, and a file that is withdrawn, not clean or waiting for a restore is still refused.
/// </summary>
public sealed record GetDownloadLinkQuery(Guid Id, int? Version, bool Inline) : IQuery<Result<DownloadLink>>;

public sealed class GetDownloadLinkHandler(ItemAccess access, IStorageStore store, IBlobStores stores, IDownloadTickets tickets, ITenantContext tenant,
    StorageCaller caller, IOptions<StorageOptions> options) : IQueryHandler<GetDownloadLinkQuery, Result<DownloadLink>>
{
    public async ValueTask<Result<DownloadLink>> Handle(GetDownloadLinkQuery query, CancellationToken ct)
    {
        var version = await caller.ManagesLifecycleAsync(ct) || await caller.ReadsForArchiveAsync(ct)
            ? await FileVersions.ReachAsManagerAsync(store, query.Id, query.Version, ct)
            : await FileVersions.ReachAsync(access, query.Id, query.Version, ct);
        if (!version.IsSuccess) return version.As<DownloadLink>();
        var (item, v) = version.Value;
        var safe = await FileVersions.SafeAsync(store, item, v, ct);
        if (!safe.IsSuccess) return safe.As<DownloadLink>();
        var lifetime = options.Value.DownloadLinkLifetime;
        var url = await FileVersions.LinkAsync(store, stores, tickets, tenant.Required.Id, item, v, query.Inline, lifetime, ct);
        return new DownloadLink(url, caller.Now + lifetime);
    }
}

/// <summary>Opens what a module-signed link names (anonymous: the signature is the authorization).</summary>
public sealed record OpenTicketQuery(string Token) : IQuery<Result<(DownloadTicket Ticket, BlobContent Content)>>;

public sealed class OpenTicketHandler(IDownloadTickets tickets, IBlobStores stores, ITenantContext tenant)
    : IQueryHandler<OpenTicketQuery, Result<(DownloadTicket Ticket, BlobContent Content)>>
{
    public async ValueTask<Result<(DownloadTicket Ticket, BlobContent Content)>> Handle(OpenTicketQuery query, CancellationToken ct)
    {
        var ticket = tickets.Unprotect(query.Token);
        // A tenant named by the request (host name, header) must be the ticket's; keys always start with their tenant.
        if (ticket is null
            || (tenant.TenantId is { } requested && requested != ticket.TenantId)
            || !ticket.BlobKey.StartsWith($"t/{ticket.TenantId}/", StringComparison.Ordinal))
            return Result.NotFound("The link is invalid or has expired.");
        var content = await stores.Get(ticket.Location ?? "").OpenAsync(ticket.BlobKey, ct);
        return content is null ? Result.NotFound("The file's content is missing from storage.") : (ticket, content);
    }
}

internal static class FileVersions
{
    /// <summary>
    /// Whether a version's bytes may be handed out (downloads, previews, share links, public folders, the office editor):
    /// never when the version is withdrawn (410 Gone), not while the virus scanner has not passed them, never when it
    /// found something (the blob's verdict covers every copy).
    /// </summary>
    public static async Task<Result> SafeAsync(IStorageStore store, Item item, FileVersion version, CancellationToken ct, bool withRestore = true, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        if (item.IsWithdrawn(version.Number)) return Gone.Of(item.Name);
        var blob = (await store.BlobsAsync([version.BlobKey], ct)).FirstOrDefault();
        var scan = blob?.Scan ?? ScanStatus.Clean;
        if (scan != ScanStatus.Clean) return Result.Conflict(NotSafe(item.Name, scan, blob?.Threat));
        return withRestore ? await RestoredAsync(store, item, blob, now, ct) : Result.Success();
    }

    /// <summary>
    /// A Deep-tier version whose class needs a restore is readable only while a restore request of its blob is ready
    /// (<see cref="RestoreRequired"/> otherwise); every other blob always is.
    /// </summary>
    public static async Task<Result> RestoredAsync(IStorageStore store, Item item, Blob? blob, DateTimeOffset now, CancellationToken ct) =>
        blob is { RestoreRequired: true } && !await store.HasReadableRestoreAsync(blob.Id, now, ct) ? RestoreRequired.Of(item.Name) : Result.Success();

    public static string NotSafe(string name, ScanStatus scan, string? threat) => scan == ScanStatus.Infected
        ? $"'{name}' contains a virus{(threat is null ? "" : $" ({threat})")}; it is quarantined and cannot be opened."
        : $"'{name}' is being checked for viruses; try again in a moment.";

    /// <summary>The store a version's blob was written to (a blob without a record is from before locations: the local disk).</summary>
    public static async Task<string> LocationAsync(IStorageStore store, FileVersion version, CancellationToken ct) =>
        (await store.BlobsAsync([version.BlobKey], ct)).FirstOrDefault()?.Location ?? "";

    /// <summary>
    /// A short-lived URL for a version: presigned by the blob's store (always absolute), or signed by the module (the local
    /// disk): absolute, or with <paramref name="forRedirect"/> the path only (<see cref="IDownloadTickets.LinkPath"/>).
    /// </summary>
    public static async Task<Uri> LinkAsync(IStorageStore store, IBlobStores stores, IDownloadTickets tickets, string tenantId, Item item,
        FileVersion version, bool inline, TimeSpan lifetime, CancellationToken ct, bool forRedirect = false)
    {
        var location = await LocationAsync(store, version, ct);
        var presigned = await stores.Get(location).GetDownloadUrlAsync(version.BlobKey, item.Name, version.ContentType, inline, lifetime, ct);
        if (presigned is not null) return presigned;
        var ticket = new DownloadTicket(tenantId, version.BlobKey, item.Name, version.ContentType, inline, location);
        return forRedirect ? tickets.LinkPath(ticket, lifetime) : tickets.Link(ticket, lifetime);
    }

    /// <summary>A file (a live one: nothing in the recycle bin) for a caller that manages the lifecycle, whatever its access lists say; the version asked for (the current one by default).</summary>
    public static async Task<Result<(Item Item, FileVersion Version)>> ReachAsManagerAsync(IStorageStore store, Guid id, int? number, CancellationToken ct)
    {
        var chain = await store.ChainAsync(id, ct);
        if (chain is null || chain.Any(i => i.IsDeleted)) return Result<(Item, FileVersion)>.NotFound(StorageMessages.NotFound);
        var item = chain[^1];
        if (item.IsFolder) return Result<(Item, FileVersion)>.Invalid(new ValidationError("A folder has no content to download."));
        var version = item.Versions.FirstOrDefault(v => v.Number == (number ?? item.CurrentVersion));
        return version is null ? Result<(Item, FileVersion)>.NotFound($"'{item.Name}' has no version {number}.") : (item, version);
    }

    /// <summary>
    /// A file the caller may read (Read data), and the version asked for (the current one by default). A file in a public
    /// folder is read by any signed-in caller (<see cref="ItemAccess.ReachToReadAsync"/>), its current version only.
    /// </summary>
    public static async Task<Result<(Item Item, FileVersion Version)>> ReachAsync(ItemAccess access, Guid id, int? number, CancellationToken ct)
    {
        var reached = await access.ReachToReadAsync(id, StorageRights.ListFolder, ct);
        if (!reached.IsSuccess) return reached.As<(Item, FileVersion)>();
        var item = reached.Value.Item;
        if (item.IsFolder) return Result<(Item, FileVersion)>.Invalid(new ValidationError("A folder has no content to download."));
        if (reached.Value.ByPublicFolder && number is { } asked && asked != item.CurrentVersion)
            return Result<(Item, FileVersion)>.Forbidden(StorageMessages.Denied);
        var version = item.Versions.FirstOrDefault(v => v.Number == (number ?? item.CurrentVersion));
        return version is null ? Result<(Item, FileVersion)>.NotFound($"'{item.Name}' has no version {number}.") : (item, version);
    }
}
