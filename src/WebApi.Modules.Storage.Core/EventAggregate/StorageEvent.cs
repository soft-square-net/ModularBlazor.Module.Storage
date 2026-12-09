using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;

/// <summary>The kinds of <see cref="StorageEvent"/>: what happened to a folder or a file.</summary>
public static class StorageEventTypes
{
    /// <summary>A folder or file was created (new folder, upload of a new file, copy).</summary>
    public const string Created = "item.created";
    /// <summary>A file got a new current version (an upload over it, an old version restored).</summary>
    public const string Versioned = "file.versioned";
    /// <summary>Renamed; <see cref="StorageEvent.Detail"/> is the old name.</summary>
    public const string Renamed = "item.renamed";
    /// <summary>Moved to another folder; <see cref="StorageEvent.Detail"/> is the old folder's id.</summary>
    public const string Moved = "item.moved";
    /// <summary>Moved to the recycle bin (a folder takes what is in it along).</summary>
    public const string Deleted = "item.deleted";
    /// <summary>Taken out of the recycle bin.</summary>
    public const string Restored = "item.restored";
    /// <summary>Removed for good, with everything below it; <see cref="StorageEvent.Detail"/> is how many items went.</summary>
    public const string Purged = "item.purged";
    /// <summary>The virus scan of the current version finished; <see cref="StorageEvent.Detail"/> is "clean" or "infected: {threat}".</summary>
    public const string Scanned = "file.scanned";
    /// <summary>A hold was placed on the file; <see cref="StorageEvent.Detail"/> is "{owner} {reference}" (and " v{n}" for one version).</summary>
    public const string HoldPlaced = "hold.placed";
    /// <summary>A hold was released; <see cref="StorageEvent.Detail"/> as for <see cref="HoldPlaced"/>.</summary>
    public const string HoldReleased = "hold.released";
    /// <summary>Earlier versions were pruned by the version retention; <see cref="StorageEvent.Detail"/> is their numbers.</summary>
    public const string VersionsPruned = "file.versions-pruned";
    /// <summary>The current version's bytes moved to another tier; <see cref="StorageEvent.Detail"/> is "{from} {to}" (Hot, Cool, Archive).</summary>
    public const string Tiered = "file.tiered";
    /// <summary>
    /// The file (<see cref="StorageEvent.FileVersion"/> null) or one version was withdrawn (taken down);
    /// <see cref="StorageEvent.Detail"/> is the reason class: legal, rights or editorial (never the note).
    /// </summary>
    public const string Withdrawn = "file.withdrawn";
    /// <summary>A withdrawal ended; <see cref="StorageEvent.Detail"/> as for <see cref="Withdrawn"/>.</summary>
    public const string Reinstated = "file.reinstated";
    /// <summary>
    /// The tenant's own placement (where new files go) was set or removed by a platform admin. Not about an item:
    /// <see cref="StorageEvent.ItemId"/> is empty; <see cref="StorageEvent.Detail"/> is "{old} -> {new}" (connection|bucket|prefix, quota).
    /// </summary>
    public const string PlacementChanged = "storage.placement-changed";
    /// <summary>A platform admin started moving the tenant's existing files to its placement; <see cref="StorageEvent.Detail"/> is "{files} files, {bytes} bytes" (and the source, when one was chosen).</summary>
    public const string MoveStarted = "storage.move-started";
    /// <summary>A move was paused, resumed or cancelled; <see cref="StorageEvent.Detail"/> is that word and the progress.</summary>
    public const string MoveChanged = "storage.move-changed";
    /// <summary>A move ended on its own; <see cref="StorageEvent.Detail"/> is "completed" or "failed: {reason}" and the progress.</summary>
    public const string MoveFinished = "storage.move-finished";
    /// <summary>A tenant-owned connection was made; <see cref="StorageEvent.Name"/> is its name, <see cref="StorageEvent.Detail"/> its provider and credential mode (never a key).</summary>
    public const string ConnectionCreated = "storage.connection-created";
    /// <summary>A tenant-owned connection's settings changed (not its keys); <see cref="StorageEvent.Detail"/> as for <see cref="ConnectionCreated"/>.</summary>
    public const string ConnectionUpdated = "storage.connection-updated";
    /// <summary>A tenant-owned connection's keys were replaced; <see cref="StorageEvent.Detail"/> is the new access key, masked.</summary>
    public const string ConnectionRotated = "storage.connection-rotated";
    /// <summary>A tenant-owned connection was removed.</summary>
    public const string ConnectionDeleted = "storage.connection-deleted";
    /// <summary>A bucket was made on a tenant-owned connection; <see cref="StorageEvent.Detail"/> is the bucket and what was applied.</summary>
    public const string BucketCreated = "storage.bucket-created";
    /// <summary>A collection folder was made; <see cref="StorageEvent.Name"/> is its name.</summary>
    public const string CollectionCreated = "storage.collection-created";
    /// <summary>A folder's own placement was set or removed; <see cref="StorageEvent.Detail"/> is "{old} -> {new}" (connection|bucket|prefix).</summary>
    public const string FolderPlacementChanged = "storage.folder-placement-changed";
    /// <summary>The fixity job found bytes that no longer match their checksum, or are missing; <see cref="StorageEvent.Name"/> is the blob key, <see cref="StorageEvent.Detail"/> what was wrong.</summary>
    public const string FixityFailed = "storage.fixity-failed";
    /// <summary>An export ticket was issued for a file version; <see cref="StorageEvent.Detail"/> is "v{n} for {tenant}" and its expiry.</summary>
    public const string ExportTicketIssued = "storage.export-ticket-issued";
    /// <summary>A restore of a Deep-tier version was asked for; <see cref="StorageEvent.Detail"/> is "{requestId}|{requester}|v{n} {speed} {days}d".</summary>
    public const string RestoreRequested = "file.restore-requested";
    /// <summary>A restore is ready (the provider made the temporary copy); <see cref="StorageEvent.Detail"/> is "{requestId}|{requester}|{availableUntil:o}".</summary>
    public const string RestoreReady = "file.restore-ready";
    /// <summary>An import by ticket ended; <see cref="StorageEvent.Detail"/> is "completed" or "failed: {reason}" and the source.</summary>
    public const string ImportFinished = "storage.import-finished";
}

/// <summary>
/// Raised by <see cref="Item"/> when something happens to it; a handler writes it to the outbox
/// (<see cref="StorageEvent"/>) in the same save, so the feed never misses a change and never shows one that was rolled back.
/// </summary>
public sealed record ItemEvent(string Type, Guid ItemId, ItemKind Kind, string Name, Guid? ParentId, int? FileVersion, string By,
    DateTimeOffset At, string? Detail = null) : IDomainEvent;

/// <summary>
/// One row of the module's outbox: the feed <c>GET /events?after=</c> that workflows (Elsa) read to react to files,
/// in order. Ids grow; rows are kept for <c>Storage:EventRetentionDays</c>.
/// </summary>
public sealed class StorageEvent : EntityBase<long>, ITenantOwned
{
    public const int TypeLength = 40;
    public const int DetailLength = 500;

    private StorageEvent() { } // EF Core

    public string TenantId { get; set; } = "";
    public string Type { get; private set; } = "";
    public Guid ItemId { get; private set; }
    public ItemKind Kind { get; private set; }
    public string Name { get; private set; } = "";
    public Guid? ParentId { get; private set; }
    public int? FileVersion { get; private set; }
    public string By { get; private set; } = "";
    public DateTimeOffset At { get; private set; }
    public string? Detail { get; private set; }

    public static StorageEvent From(ItemEvent e) => new()
    {
        Type = e.Type,
        ItemId = e.ItemId,
        Kind = e.Kind,
        Name = e.Name,
        ParentId = e.ParentId,
        FileVersion = e.FileVersion,
        By = e.By,
        At = e.At,
        Detail = e.Detail is { Length: > DetailLength } text ? text[..DetailLength] : e.Detail
    };
}
