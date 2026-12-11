using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.OfficeAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PersonAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ShareAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Items;

/// <summary>
/// The module's data for the use cases (the current tenant's database), and its unit of work: <see cref="Add"/> and
/// <see cref="Remove"/> stage changes, changes to loaded entities are tracked, <see cref="SaveAsync"/> writes everything
/// in one transaction.
/// </summary>
/// <summary>How many blobs, and how many bytes, are in a location ("" is the module's disk).</summary>
public sealed record BlobsAt(string Location, long Count, long Bytes);

/// <summary>What the fixity job knows: blobs in use with a checksum, without one, whose last check failed, and the oldest verification of a hashed blob.</summary>
public sealed record FixityCounts(long Hashed, long Unhashed, long Broken, DateTimeOffset? OldestCheck);

public interface IStorageStore
{
    /// <summary>The item and the folders above it, from the top down (item last); null when the item does not exist.</summary>
    Task<IReadOnlyList<Item>?> ChainAsync(Guid id, CancellationToken ct);

    /// <summary>A folder's items that are not in the recycle bin.</summary>
    Task<IReadOnlyList<Item>> ChildrenAsync(Guid folderId, CancellationToken ct);

    /// <summary>A folder's item with this name (without case), not deleted.</summary>
    Task<Item?> ChildByNameAsync(Guid folderId, string name, CancellationToken ct);

    /// <summary>The names (keys) used in a folder that start like <paramref name="name"/>, for "keep both" numbering.</summary>
    Task<IReadOnlySet<string>> NameKeysAsync(Guid folderId, CancellationToken ct);

    /// <summary>Which of these folders have subfolders that are not deleted (the navigation tree's expand arrows).</summary>
    Task<IReadOnlySet<Guid>> WithSubfoldersAsync(IReadOnlyCollection<Guid> folderIds, CancellationToken ct);

    /// <summary>Every folder of the tenant that is not deleted and not under a deleted folder (the <c>storage.folders</c> lookup).</summary>
    Task<IReadOnlyList<Item>> LiveFoldersAsync(CancellationToken ct);

    /// <summary>Everything below a folder that is not deleted and not under a deleted folder, by depth.</summary>
    Task<IReadOnlyList<Item>> LiveDescendantsAsync(Item folder, CancellationToken ct);

    /// <summary>Everything below a folder, deleted or not (a purge removes it all).</summary>
    Task<IReadOnlyList<Item>> SubtreeAsync(Item folder, CancellationToken ct);

    /// <summary>Items deleted themselves (not those only under a deleted folder), newest first; only <paramref name="deletedBy"/>'s when given.</summary>
    Task<IReadOnlyList<Item>> RecycleBinAsync(string? deletedBy, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> items deleted before <paramref name="before"/>, oldest first (the bin's retention).</summary>
    Task<IReadOnlyList<Item>> DeletedBeforeAsync(DateTimeOffset before, int take, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> blobs no version uses any more.</summary>
    Task<IReadOnlyList<Blob>> UnusedBlobsAsync(int take, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> uploads that can no longer be resumed.</summary>
    Task<IReadOnlyList<UploadSession>> ExpiredUploadsAsync(DateTimeOffset now, int take, CancellationToken ct);

    /// <summary>Levels below a folder (0 when it has no subfolders).</summary>
    Task<int> SubtreeHeightAsync(Item folder, CancellationToken ct);

    Task<Item?> TopFolderAsync(FolderRole role, CancellationToken ct);

    Task<Item?> HomeAsync(Guid homesId, string userId, CancellationToken ct);

    Task<IReadOnlyList<Blob>> BlobsAsync(IReadOnlyCollection<string> keys, CancellationToken ct);

    Task<UploadSession?> UploadAsync(Guid id, CancellationToken ct);

    /// <summary>Bytes the tenant keeps (every blob once, however many copies use it) and bytes of uploads under way.</summary>
    Task<(long Used, long Pending)> UsageAsync(CancellationToken ct);

    /// <summary>
    /// Finds a system folder, or creates and saves it; when another request created it at the same moment (the key or
    /// the name collides), returns that one.
    /// </summary>
    Task<Item> EnsureAsync(Func<CancellationToken, Task<Item?>> find, Func<Item> create, CancellationToken ct);

    /// <summary>Items with an explicit allow entry for this user (shared with them), not deleted themselves, newest first.</summary>
    Task<IReadOnlyList<Item>> SharedWithAsync(string userId, int take, CancellationToken ct);

    Task<StoragePerson?> PersonAsync(string userId, CancellationToken ct);

    /// <summary>People whose name or email contains <paramref name="search"/> (lower case), by name.</summary>
    Task<IReadOnlyList<StoragePerson>> SearchPeopleAsync(string search, int take, CancellationToken ct);

    Task<IReadOnlyList<StoragePerson>> PeopleAsync(IReadOnlyCollection<string> userIds, CancellationToken ct);

    /// <summary>An item's share links, oldest first.</summary>
    Task<IReadOnlyList<ShareLink>> LinksOfAsync(Guid itemId, CancellationToken ct);

    Task<ShareLink?> LinkAsync(Guid id, CancellationToken ct);

    Task<ShareLink?> LinkByTokenAsync(string token, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> events after id <paramref name="after"/> that happened by <paramref name="upTo"/>, oldest first.</summary>
    Task<IReadOnlyList<StorageEvent>> EventsAsync(long after, DateTimeOffset upTo, int take, CancellationToken ct);

    /// <summary>Removes the events that happened before <paramref name="before"/>; returns how many.</summary>
    Task<int> DeleteEventsBeforeAsync(DateTimeOffset before, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> blobs waiting for the virus scanner, oldest first.</summary>
    Task<IReadOnlyList<Blob>> BlobsToScanAsync(int take, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> clean blobs waiting for a thumbnail, oldest first.</summary>
    Task<IReadOnlyList<Blob>> BlobsToThumbnailAsync(int take, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> clean blobs with a thumbnail whose pixel size was never read (images stored before sizes were kept at upload), oldest first.</summary>
    Task<IReadOnlyList<Blob>> BlobsToMeasureAsync(int take, CancellationToken ct);

    /// <summary>The files (deleted or not) with a version whose bytes are <paramref name="blobKey"/>.</summary>
    Task<IReadOnlyList<Item>> FilesWithBlobAsync(string blobKey, CancellationToken ct);

    /// <summary>These items (deleted or not); missing ones are left out.</summary>
    Task<IReadOnlyList<Item>> ItemsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>A kept rendition by its key.</summary>
    Task<Rendition?> RenditionAsync(string key, CancellationToken ct);

    /// <summary>Every kept rendition of a file (a withdrawal deletes those of the withdrawn versions).</summary>
    Task<IReadOnlyList<Rendition>> RenditionsOfAsync(Guid itemId, CancellationToken ct);

    /// <summary>Records a kept rendition and saves; false when it was recorded already (by another request).</summary>
    Task<bool> TryAddRenditionAsync(Rendition rendition, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> renditions last checked before <paramref name="before"/>, checked longest ago first.</summary>
    Task<IReadOnlyList<Rendition>> RenditionsToCheckAsync(DateTimeOffset before, int take, CancellationToken ct);

    /// <summary>The office editor's lock on a file (expired or not); null when it has none.</summary>
    Task<WopiLock?> WopiLockAsync(Guid itemId, CancellationToken ct);

    /// <summary>Records a new lock and saves; false when another request locked the file first.</summary>
    Task<bool> TryAddWopiLockAsync(WopiLock wopiLock, CancellationToken ct);

    /// <summary>The holds on these files.</summary>
    Task<IReadOnlyList<Hold>> HoldsOfAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct);

    Task<Hold?> HoldAsync(Guid id, CancellationToken ct);

    /// <summary>Every hold an owner placed for a reference.</summary>
    Task<IReadOnlyList<Hold>> HoldsByReferenceAsync(string owner, string reference, CancellationToken ct);

    /// <summary>Whether any file below the folder is on hold.</summary>
    Task<bool> AnyHeldBelowAsync(Item folder, CancellationToken ct);

    /// <summary>
    /// Up to <paramref name="take"/> files (not deleted, not in <paramref name="except"/>) with at least
    /// <paramref name="minVersions"/> versions, or with an earlier version made before <paramref name="createdBefore"/>:
    /// the version retention's candidates.
    /// </summary>
    Task<IReadOnlyList<Item>> FilesWithEarlierVersionsAsync(IReadOnlyCollection<Guid> except, int minVersions, DateTimeOffset? createdBefore, int take,
        CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> blobs waiting to move to another tier, oldest first.</summary>
    Task<IReadOnlyList<Blob>> BlobsToMoveAsync(int take, CancellationToken ct);

    /// <summary>The tenant's own placement (set by a platform admin), tracked; null when it has none.</summary>
    Task<PlacementSetting?> PlacementSettingAsync(CancellationToken ct);

    /// <summary>The tenant's own connections, by name, tracked.</summary>
    Task<IReadOnlyList<ConnectionSetting>> ConnectionSettingsAsync(CancellationToken ct);

    /// <summary>The tenant's own connection of this name (case-insensitive), tracked; null when there is none.</summary>
    Task<ConnectionSetting?> ConnectionSettingAsync(string name, CancellationToken ct);

    /// <summary>The tenant's own connections, read only (not tracked): for building clients.</summary>
    Task<IReadOnlyList<ConnectionSetting>> ConnectionSettingsReadOnlyAsync(CancellationToken ct);

    /// <summary>Whether a blob, an open upload or a move is still at a location on this connection (so the connection cannot go).</summary>
    Task<bool> AnythingAtConnectionAsync(string connection, CancellationToken ct);

    /// <summary>The tenant's move job that can still do something (running, paused or failed), tracked; null when there is none.</summary>
    Task<MoveJob?> ActiveMoveJobAsync(CancellationToken ct);

    /// <summary>The tenant's latest move job, tracked (the active one, else the one that ended last); null when it never moved.</summary>
    Task<MoveJob?> LatestMoveJobAsync(CancellationToken ct);

    /// <summary>
    /// Blobs of <paramref name="tier"/> in use that are not at <paramref name="location"/> ("" is the module's disk), grouped by
    /// where they are. Blobs with a tier move waiting are left out: that move puts them where their tier says.
    /// </summary>
    Task<IReadOnlyList<BlobsAt>> BlobsOutsideAsync(StorageTier tier, string location, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> blobs of <paramref name="tier"/> that are not at <paramref name="location"/>, tracked (see <see cref="BlobsOutsideAsync"/>); only those in <paramref name="source"/> when it is given.</summary>
    Task<IReadOnlyList<Blob>> BlobsToRelocateAsync(StorageTier tier, string location, string? source, int take, CancellationToken ct);

    /// <summary>The folder placements of these folders, tracked.</summary>
    Task<IReadOnlyList<FolderPlacement>> FolderPlacementsAsync(IReadOnlyCollection<Guid> folderIds, CancellationToken ct);

    /// <summary>A folder's own placement, tracked; null when it has none.</summary>
    Task<FolderPlacement?> FolderPlacementOfFolderAsync(Guid folderId, CancellationToken ct);

    /// <summary>A folder placement by its id, tracked; null when it is gone.</summary>
    Task<FolderPlacement?> FolderPlacementAsync(Guid id, CancellationToken ct);

    /// <summary>Whether any blob (or open upload) was written under this folder placement.</summary>
    Task<bool> AnyBlobUnderPlacementAsync(Guid placementId, CancellationToken ct);

    /// <summary>Whether any folder placement has this tier configured.</summary>
    Task<bool> AnyFolderPlacementWithTierAsync(Core.BlobAggregate.StorageTier tier, CancellationToken ct);

    /// <summary>Whether a folder placement (or one of its tiers) uses this connection.</summary>
    Task<bool> AnyFolderPlacementUsesConnectionAsync(string connection, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> blobs in use without a checksum, oldest first, tracked.</summary>
    Task<IReadOnlyList<Blob>> BlobsToHashAsync(int take, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> blobs in use with a checksum last verified before <paramref name="before"/> (or never), longest ago first, tracked.</summary>
    Task<IReadOnlyList<Blob>> BlobsToVerifyAsync(DateTimeOffset before, int take, CancellationToken ct);

    /// <summary>How many blobs in use have a checksum, have none, and failed their last check; the oldest verification.</summary>
    Task<FixityCounts> FixityCountsAsync(CancellationToken ct);

    /// <summary>Whether a restore of this blob is ready and its temporary copy has not expired at <paramref name="now"/>.</summary>
    Task<bool> HasReadableRestoreAsync(string blobKey, DateTimeOffset now, CancellationToken ct);

    /// <summary>A restore request by id, tracked.</summary>
    Task<Core.RestoreAggregate.RestoreRequest?> RestoreAsync(Guid id, CancellationToken ct);

    /// <summary>Restore requests, newest first (not tracked): <paramref name="by"/> only that requester's, <paramref name="activeOnly"/> only those not ended.</summary>
    Task<IReadOnlyList<Core.RestoreAggregate.RestoreRequest>> RestoresAsync(string? by, bool activeOnly, int take, CancellationToken ct);

    /// <summary>The restore requests of a blob that are not ended, tracked.</summary>
    Task<IReadOnlyList<Core.RestoreAggregate.RestoreRequest>> ActiveRestoresOfBlobAsync(string blobKey, CancellationToken ct);

    /// <summary>Requests the processor has to look at: new ones, in-progress ones not checked since <paramref name="pollBefore"/>, ready ones to announce or to expire; tracked.</summary>
    Task<IReadOnlyList<Core.RestoreAggregate.RestoreRequest>> RestoresDueAsync(DateTimeOffset now, DateTimeOffset pollBefore, int take, CancellationToken ct);

    /// <summary>Requests the provider accepted in [<paramref name="from"/>, <paramref name="to"/>), not tracked (the cost report).</summary>
    Task<IReadOnlyList<Core.RestoreAggregate.RestoreRequest>> RestoresStartedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    /// <summary>Blobs whose last fixity check failed, newest first.</summary>
    Task<IReadOnlyList<Blob>> BrokenBlobsAsync(int take, CancellationToken ct);

    /// <summary>The tenant's import of this id, tracked.</summary>
    Task<ImportJob?> ImportAsync(Guid id, CancellationToken ct);

    /// <summary>The tenant's import made from this ticket (any state), if any.</summary>
    Task<ImportJob?> ImportOfTicketAsync(Guid ticketId, CancellationToken ct);

    /// <summary>The latest imports, newest first.</summary>
    Task<IReadOnlyList<ImportJob>> ImportsAsync(int take, CancellationToken ct);

    /// <summary>Up to <paramref name="take"/> imports to run: pending, or running since before <paramref name="staleBefore"/> (their replica died); oldest first, tracked.</summary>
    Task<IReadOnlyList<ImportJob>> ImportsToRunAsync(DateTimeOffset staleBefore, int take, CancellationToken ct);

    void Add<T>(T entity) where T : class;

    void Remove<T>(T entity) where T : class;

    Task SaveAsync(CancellationToken ct);

    /// <summary>Saves a moved item and rewrites the paths of everything below it, in one transaction.</summary>
    Task SaveMoveAsync(Item item, string oldPath, int oldDepth, CancellationToken ct);
}
