using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using Microsoft.EntityFrameworkCore;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PersonAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.OfficeAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ShareAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.AccessControl;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;

/// <summary><see cref="IStorageStore"/> on the request's <see cref="StorageDbContext"/> (the current tenant's database).</summary>
internal sealed class StorageStore(StorageDbContext db) : IStorageStore
{
    public async Task<IReadOnlyList<Item>?> ChainAsync(Guid id, CancellationToken ct)
    {
        var item = await db.Items.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return null;
        var ancestorIds = item.AncestorIds();
        if (ancestorIds.Count == 0) return [item];
        var ancestors = await db.Items.Where(i => ancestorIds.Contains(i.Id)).ToListAsync(ct);
        // A missing ancestor means a broken tree (or another tenant's path): treat the item as unreachable.
        if (ancestors.Count != ancestorIds.Count) return null;
        return [.. ancestors.OrderBy(i => i.Depth), item];
    }

    public async Task<IReadOnlyList<Item>> LiveFoldersAsync(CancellationToken ct)
    {
        var folders = await db.Items.Where(i => i.Kind == ItemKind.Folder && i.DeletedAt == null).ToListAsync(ct);
        // A folder whose ancestor is in the recycle bin is not live: keep the folders whose whole chain was loaded.
        var live = folders.Select(f => f.Id).ToHashSet();
        return [.. folders.Where(f => f.AncestorIds().All(live.Contains)).OrderBy(f => f.Depth)];
    }

    public async Task<IReadOnlyList<Item>> ChildrenAsync(Guid folderId, CancellationToken ct) =>
        await db.Items.Where(i => i.ParentId == folderId && i.DeletedAt == null).ToListAsync(ct);

    public Task<Item?> ChildByNameAsync(Guid folderId, string name, CancellationToken ct)
    {
        var key = ItemNames.Key(name);
        return db.Items.FirstOrDefaultAsync(i => i.ParentId == folderId && i.NameKey == key && i.DeletedAt == null, ct);
    }

    public async Task<IReadOnlySet<string>> NameKeysAsync(Guid folderId, CancellationToken ct) =>
        (await db.Items.Where(i => i.ParentId == folderId && i.DeletedAt == null).Select(i => i.NameKey).ToListAsync(ct)).ToHashSet();

    public async Task<IReadOnlySet<Guid>> WithSubfoldersAsync(IReadOnlyCollection<Guid> folderIds, CancellationToken ct)
    {
        if (folderIds.Count == 0) return new HashSet<Guid>();
        var ids = folderIds.Select(id => (Guid?)id).ToArray();
        var parents = await db.Items
            .Where(i => ids.Contains(i.ParentId) && i.Kind == ItemKind.Folder && i.DeletedAt == null)
            .Select(i => i.ParentId!.Value).Distinct().ToListAsync(ct);
        return parents.ToHashSet();
    }

    public async Task<IReadOnlyList<Item>> LiveDescendantsAsync(Item folder, CancellationToken ct)
    {
        var all = await Below(folder).OrderBy(i => i.Depth).ToListAsync(ct);
        var excluded = new HashSet<Guid>();
        var live = new List<Item>();
        foreach (var item in all)
        {
            if (item.IsDeleted || item.ParentId is { } parent && excluded.Contains(parent)) excluded.Add(item.Id);
            else live.Add(item);
        }
        return live;
    }

    public async Task<IReadOnlyList<Item>> SubtreeAsync(Item folder, CancellationToken ct) =>
        await Below(folder).OrderBy(i => i.Depth).ToListAsync(ct);

    public async Task<IReadOnlyList<Item>> RecycleBinAsync(string? deletedBy, CancellationToken ct)
    {
        var query = db.Items.Where(i => i.DeletedAt != null);
        if (deletedBy is not null) query = query.Where(i => i.DeletedBy == deletedBy);
        return await query.OrderByDescending(i => i.DeletedAt).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Item>> DeletedBeforeAsync(DateTimeOffset before, int take, CancellationToken ct) =>
        await db.Items.Where(i => i.DeletedAt != null && i.DeletedAt < before).OrderBy(i => i.DeletedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<Blob>> UnusedBlobsAsync(int take, CancellationToken ct) =>
        await db.Blobs.Where(b => b.References <= 0).OrderBy(b => b.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<UploadSession>> ExpiredUploadsAsync(DateTimeOffset now, int take, CancellationToken ct) =>
        await db.Uploads.Where(u => u.ExpiresAt < now).OrderBy(u => u.ExpiresAt).Take(take).ToListAsync(ct);

    public async Task<int> SubtreeHeightAsync(Item folder, CancellationToken ct)
    {
        var deepest = await Below(folder).Select(i => (int?)i.Depth).MaxAsync(ct);
        return deepest is { } depth ? depth - folder.Depth : 0;
    }

    public Task<Item?> TopFolderAsync(FolderRole role, CancellationToken ct) =>
        db.Items.FirstOrDefaultAsync(i => i.Role == role && i.ParentId == null, ct);

    public Task<Item?> HomeAsync(Guid homesId, string userId, CancellationToken ct)
    {
        var key = ItemNames.Key(userId);
        return db.Items.FirstOrDefaultAsync(i => i.ParentId == homesId && i.Role == FolderRole.Home && i.NameKey == key, ct);
    }

    public async Task<IReadOnlyList<Blob>> BlobsAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        keys.Count == 0 ? [] : await db.Blobs.Where(b => keys.Contains(b.Id)).ToListAsync(ct);

    public async Task<(long Used, long Pending)> UsageAsync(CancellationToken ct)
    {
        var used = await db.Blobs.SumAsync(b => (long?)b.Size, ct) ?? 0;
        var pending = await db.Uploads.SumAsync(u => (long?)u.Size, ct) ?? 0;
        return (used, pending);
    }

    public Task<UploadSession?> UploadAsync(Guid id, CancellationToken ct) =>
        db.Uploads.FirstOrDefaultAsync(u => u.Id == id, ct);

    public async Task<Item> EnsureAsync(Func<CancellationToken, Task<Item?>> find, Func<Item> create, CancellationToken ct)
    {
        if (await find(ct) is { } found) return found;
        var item = create();
        db.Items.Add(item);
        try
        {
            await db.SaveChangesAsync(ct);
            return item;
        }
        catch (DbUpdateException)
        {
            // Another request created it first (same key, or same name in the folder).
            db.Entry(item).State = EntityState.Detached;
            return await find(ct) ?? throw new InvalidOperationException($"Could not create the system folder '{item.Name}'.");
        }
    }

    public async Task<IReadOnlyList<Hold>> HoldsOfAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct) =>
        itemIds.Count == 0 ? [] : await db.Holds.Where(h => itemIds.Contains(h.ItemId)).ToListAsync(ct);

    public Task<Hold?> HoldAsync(Guid id, CancellationToken ct) => db.Holds.FirstOrDefaultAsync(h => h.Id == id, ct);

    public async Task<IReadOnlyList<Hold>> HoldsByReferenceAsync(string owner, string reference, CancellationToken ct) =>
        await db.Holds.Where(h => h.Owner == owner && h.Reference == reference).ToListAsync(ct);

    public Task<bool> AnyHeldBelowAsync(Item folder, CancellationToken ct) =>
        Below(folder).AnyAsync(i => db.Holds.Any(h => h.ItemId == i.Id), ct);

    public async Task<IReadOnlyList<Item>> FilesWithEarlierVersionsAsync(IReadOnlyCollection<Guid> except, int minVersions, DateTimeOffset? createdBefore,
        int take, CancellationToken ct)
    {
        var files = db.Items.Where(i => i.Kind == ItemKind.File && i.DeletedAt == null && !except.Contains(i.Id));
        files = createdBefore is { } cutoff
            ? files.Where(i => i.Versions.Count >= minVersions || i.Versions.Any(v => v.Number != i.CurrentVersion && v.CreatedAt < cutoff))
            : files.Where(i => i.Versions.Count >= minVersions);
        return await files.OrderBy(i => i.Id).Take(take).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Blob>> BlobsToMoveAsync(int take, CancellationToken ct) =>
        await db.Blobs.Where(b => b.TargetTier != null && b.References > 0).OrderBy(b => b.CreatedAt).Take(take).ToListAsync(ct);

    public Task<PlacementSetting?> PlacementSettingAsync(CancellationToken ct) =>
        db.Set<PlacementSetting>().OrderBy(p => p.UpdatedAt).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<ConnectionSetting>> ConnectionSettingsAsync(CancellationToken ct) =>
        await db.Set<ConnectionSetting>().OrderBy(c => c.Name).ToListAsync(ct);

    public Task<ConnectionSetting?> ConnectionSettingAsync(string name, CancellationToken ct)
    {
        var n = (name ?? "").Trim().ToLower();
        return db.Set<ConnectionSetting>().FirstOrDefaultAsync(c => c.Name == n, ct);
    }

    public async Task<IReadOnlyList<ConnectionSetting>> ConnectionSettingsReadOnlyAsync(CancellationToken ct) =>
        await db.Set<ConnectionSetting>().AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);

    public async Task<bool> AnythingAtConnectionAsync(string connection, CancellationToken ct)
    {
        var prefix = connection.Trim() + "|";
        return await db.Blobs.AnyAsync(b => b.Location != null && b.Location.StartsWith(prefix), ct)
            || await db.Uploads.AnyAsync(u => u.Location != null && u.Location.StartsWith(prefix), ct);
    }

    public Task<MoveJob?> ActiveMoveJobAsync(CancellationToken ct) =>
        db.Set<MoveJob>().Where(j => j.Status == MoveStatus.Running || j.Status == MoveStatus.Paused || j.Status == MoveStatus.Failed)
            .OrderByDescending(j => j.StartedAt).FirstOrDefaultAsync(ct);

    public async Task<MoveJob?> LatestMoveJobAsync(CancellationToken ct) =>
        await ActiveMoveJobAsync(ct) ?? await db.Set<MoveJob>().OrderByDescending(j => j.UpdatedAt).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<FolderPlacement>> FolderPlacementsAsync(IReadOnlyCollection<Guid> folderIds, CancellationToken ct) =>
        folderIds.Count == 0 ? [] : await db.Set<FolderPlacement>().Where(p => folderIds.Contains(p.FolderId)).ToListAsync(ct);

    public Task<FolderPlacement?> FolderPlacementOfFolderAsync(Guid folderId, CancellationToken ct) =>
        db.Set<FolderPlacement>().FirstOrDefaultAsync(p => p.FolderId == folderId, ct);

    public Task<FolderPlacement?> FolderPlacementAsync(Guid id, CancellationToken ct) =>
        db.Set<FolderPlacement>().FirstOrDefaultAsync(p => p.Id == id, ct);

    public async Task<bool> AnyBlobUnderPlacementAsync(Guid placementId, CancellationToken ct) =>
        await db.Blobs.AnyAsync(b => b.PlacementId == placementId, ct) || await db.Uploads.AnyAsync(u => u.PlacementId == placementId, ct);

    public async Task<bool> AnyFolderPlacementWithTierAsync(StorageTier tier, CancellationToken ct) => tier switch
    {
        StorageTier.Cool => await db.Set<FolderPlacement>().AnyAsync(p => p.CoolBucket != null || p.CoolConnection != null, ct),
        StorageTier.Archive => await db.Set<FolderPlacement>().AnyAsync(p => p.ArchiveBucket != null || p.ArchiveConnection != null, ct),
        StorageTier.Deep => await db.Set<FolderPlacement>().AnyAsync(p => p.DeepBucket != null || p.DeepConnection != null, ct),
        _ => await db.Set<FolderPlacement>().AnyAsync(ct)
    };

    public async Task<bool> AnyFolderPlacementUsesConnectionAsync(string connection, CancellationToken ct)
    {
        var name = connection.Trim().ToLower();
        return await db.Set<FolderPlacement>().AnyAsync(p => p.Connection.ToLower() == name
            || p.CoolConnection != null && p.CoolConnection.ToLower() == name || p.ArchiveConnection != null && p.ArchiveConnection.ToLower() == name
            || p.DeepConnection != null && p.DeepConnection.ToLower() == name, ct);
    }

    public Task<bool> HasReadableRestoreAsync(string blobKey, DateTimeOffset now, CancellationToken ct) =>
        db.RestoreRequests.AsNoTracking().AnyAsync(r => r.BlobKey == blobKey && r.Status == RestoreStatus.Ready && r.AvailableUntil > now, ct);

    public Task<RestoreRequest?> RestoreAsync(Guid id, CancellationToken ct) => db.RestoreRequests.FirstOrDefaultAsync(r => r.Id == id, ct);

    public async Task<IReadOnlyList<RestoreRequest>> RestoresAsync(string? by, bool activeOnly, int take, CancellationToken ct)
    {
        var requests = db.RestoreRequests.AsNoTracking().AsQueryable();
        if (by is not null) requests = requests.Where(r => r.RequestedBy == by);
        if (activeOnly) requests = requests.Where(r => r.Status == RestoreStatus.Requested || r.Status == RestoreStatus.InProgress || r.Status == RestoreStatus.Ready);
        return await requests.OrderByDescending(r => r.RequestedAt).Take(take).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<RestoreRequest>> ActiveRestoresOfBlobAsync(string blobKey, CancellationToken ct) =>
        await db.RestoreRequests.Where(r => r.BlobKey == blobKey
            && (r.Status == RestoreStatus.Requested || r.Status == RestoreStatus.InProgress || r.Status == RestoreStatus.Ready)).ToListAsync(ct);

    public async Task<IReadOnlyList<RestoreRequest>> RestoresDueAsync(DateTimeOffset now, DateTimeOffset pollBefore, int take, CancellationToken ct) =>
        await db.RestoreRequests.Where(r => r.Status == RestoreStatus.Requested
                || r.Status == RestoreStatus.InProgress && (r.LastCheckedAt == null || r.LastCheckedAt < pollBefore)
                || r.Status == RestoreStatus.Ready && (r.AvailableUntil == null || r.AvailableUntil <= now)
                || r.Status == RestoreStatus.Ready && r.NotifiedAt == null)
            .OrderBy(r => r.RequestedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<RestoreRequest>> RestoresStartedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        await db.RestoreRequests.AsNoTracking().Where(r => r.StartedAt >= from && r.StartedAt < to).ToListAsync(ct);

    public async Task<IReadOnlyList<Blob>> BlobsToHashAsync(int take, CancellationToken ct) =>
        await db.Blobs.Where(b => b.Sha256 == null && b.FixityError == null && b.References > 0 && !b.RestoreRequired).OrderBy(b => b.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<Blob>> BlobsToVerifyAsync(DateTimeOffset before, int take, CancellationToken ct) =>
        await db.Blobs.Where(b => b.Sha256 != null && b.References > 0 && !b.RestoreRequired && (b.FixityCheckedAt == null || b.FixityCheckedAt < before))
            .OrderBy(b => b.FixityCheckedAt).ThenBy(b => b.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<FixityCounts> FixityCountsAsync(CancellationToken ct)
    {
        var live = db.Blobs.Where(b => b.References > 0);
        var hashed = await live.LongCountAsync(b => b.Sha256 != null, ct);
        var unhashed = await live.LongCountAsync(b => b.Sha256 == null, ct);
        var broken = await live.LongCountAsync(b => b.FixityError != null, ct);
        var oldest = hashed == 0 ? null : (await live.Where(b => b.Sha256 != null).OrderBy(b => b.FixityCheckedAt).Select(b => b.FixityCheckedAt).FirstOrDefaultAsync(ct));
        return new FixityCounts(hashed, unhashed, broken, oldest);
    }

    public async Task<IReadOnlyList<Blob>> BrokenBlobsAsync(int take, CancellationToken ct) =>
        await db.Blobs.AsNoTracking().Where(b => b.FixityError != null && b.References > 0).OrderByDescending(b => b.FixityCheckedAt).Take(take).ToListAsync(ct);

    public Task<ImportJob?> ImportAsync(Guid id, CancellationToken ct) => db.Set<ImportJob>().FirstOrDefaultAsync(j => j.Id == id, ct);

    public Task<ImportJob?> ImportOfTicketAsync(Guid ticketId, CancellationToken ct) => db.Set<ImportJob>().FirstOrDefaultAsync(j => j.TicketId == ticketId, ct);

    public async Task<IReadOnlyList<ImportJob>> ImportsAsync(int take, CancellationToken ct) =>
        await db.Set<ImportJob>().AsNoTracking().OrderByDescending(j => j.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<ImportJob>> ImportsToRunAsync(DateTimeOffset staleBefore, int take, CancellationToken ct) =>
        await db.Set<ImportJob>().Where(j => j.Status == ImportStatus.Pending || j.Status == ImportStatus.Running && j.UpdatedAt < staleBefore)
            .OrderBy(j => j.CreatedAt).Take(take).ToListAsync(ct);

    // A blob's location is null for the module's disk (the empty string is a null on Oracle): compare with null semantics.
    private IQueryable<Blob> Outside(StorageTier tier, string location)
    {
        var at = location.Length == 0 ? null : location;
        // Blobs written under a folder's own placement (a collection) are where that placement says: not this tenant move's.
        return db.Blobs.Where(b => b.Tier == tier && b.TargetTier == null && b.References > 0 && b.PlacementId == null && !b.RestoreRequired && b.Location != at);
    }

    public async Task<IReadOnlyList<BlobsAt>> BlobsOutsideAsync(StorageTier tier, string location, CancellationToken ct) =>
        (await Outside(tier, location).GroupBy(b => b.Location).Select(g => new { Location = g.Key, Count = g.LongCount(), Bytes = g.Sum(b => b.Size) }).ToListAsync(ct))
        .Select(g => new BlobsAt(g.Location ?? "", g.Count, g.Bytes)).ToList();

    public async Task<IReadOnlyList<Blob>> BlobsToRelocateAsync(StorageTier tier, string location, string? source, int take, CancellationToken ct)
    {
        var blobs = Outside(tier, location);
        if (source is not null)
        {
            var from = source.Length == 0 ? null : source;
            blobs = blobs.Where(b => b.Location == from);
        }
        return await blobs.OrderBy(b => b.CreatedAt).Take(take).ToListAsync(ct);
    }

    public void Add<T>(T entity) where T : class => db.Add(entity);

    public void Remove<T>(T entity) where T : class => db.Remove(entity);

    public async Task<IReadOnlyList<Item>> SharedWithAsync(string userId, int take, CancellationToken ct) =>
        await db.Items.Where(i => i.DeletedAt == null && i.Entries.Any(e =>
                e.PrincipalKind == PrincipalKind.User && e.PrincipalId == userId && e.Type == AceType.Allow))
            .OrderByDescending(i => i.ModifiedAt).Take(take).ToListAsync(ct);

    public Task<StoragePerson?> PersonAsync(string userId, CancellationToken ct) =>
        db.People.FirstOrDefaultAsync(p => p.UserId == userId, ct);

    public async Task<IReadOnlyList<StoragePerson>> SearchPeopleAsync(string search, int take, CancellationToken ct) =>
        await db.People.Where(p => p.SearchKey.Contains(search)).OrderBy(p => p.Name).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<StoragePerson>> PeopleAsync(IReadOnlyCollection<string> userIds, CancellationToken ct) =>
        userIds.Count == 0 ? [] : await db.People.Where(p => userIds.Contains(p.UserId)).ToListAsync(ct);

    public async Task<IReadOnlyList<ShareLink>> LinksOfAsync(Guid itemId, CancellationToken ct) =>
        await db.ShareLinks.Where(l => l.ItemId == itemId).OrderBy(l => l.CreatedAt).ToListAsync(ct);

    public Task<ShareLink?> LinkAsync(Guid id, CancellationToken ct) => db.ShareLinks.FirstOrDefaultAsync(l => l.Id == id, ct);

    public Task<ShareLink?> LinkByTokenAsync(string token, CancellationToken ct) => db.ShareLinks.FirstOrDefaultAsync(l => l.Token == token, ct);

    public async Task<IReadOnlyList<StorageEvent>> EventsAsync(long after, DateTimeOffset upTo, int take, CancellationToken ct) =>
        await db.Events.Where(e => e.Id > after && e.At <= upTo).OrderBy(e => e.Id).Take(take).ToListAsync(ct);

    public Task<int> DeleteEventsBeforeAsync(DateTimeOffset before, CancellationToken ct) =>
        db.Events.Where(e => e.At < before).ExecuteDeleteAsync(ct);

    public async Task<IReadOnlyList<Blob>> BlobsToScanAsync(int take, CancellationToken ct) =>
        await db.Blobs.Where(b => b.Scan == ScanStatus.Pending && b.References > 0).OrderBy(b => b.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<Blob>> BlobsToThumbnailAsync(int take, CancellationToken ct) =>
        await db.Blobs.Where(b => b.Thumbnail == ThumbnailState.Pending && b.Scan == ScanStatus.Clean && b.References > 0)
            .OrderBy(b => b.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<Blob>> BlobsToMeasureAsync(int take, CancellationToken ct) =>
        await db.Blobs.Where(b => b.Thumbnail == ThumbnailState.Ready && b.Width == null && b.Scan == ScanStatus.Clean && b.References > 0)
            .OrderBy(b => b.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<Item>> FilesWithBlobAsync(string blobKey, CancellationToken ct) =>
        await db.Items.Where(i => i.Kind == ItemKind.File && i.Versions.Any(v => v.BlobKey == blobKey)).ToListAsync(ct);

    public async Task<IReadOnlyList<Item>> ItemsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await db.Items.Where(i => ids.Contains(i.Id)).ToListAsync(ct);

    public Task<Rendition?> RenditionAsync(string key, CancellationToken ct) => db.Renditions.FirstOrDefaultAsync(r => r.Id == key, ct);

    public async Task<IReadOnlyList<Rendition>> RenditionsOfAsync(Guid itemId, CancellationToken ct) =>
        await db.Renditions.Where(r => r.ItemId == itemId).ToListAsync(ct);

    public async Task<bool> TryAddRenditionAsync(Rendition rendition, CancellationToken ct)
    {
        db.Renditions.Add(rendition);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(rendition).State = EntityState.Detached;
            if (await db.Renditions.AsNoTracking().AnyAsync(r => r.Id == rendition.Id, ct)) return false; // another request kept it first
            throw;
        }
    }

    public async Task<IReadOnlyList<Rendition>> RenditionsToCheckAsync(DateTimeOffset before, int take, CancellationToken ct) =>
        await db.Renditions.Where(r => r.CheckedAt < before).OrderBy(r => r.CheckedAt).Take(take).ToListAsync(ct);

    public Task<WopiLock?> WopiLockAsync(Guid itemId, CancellationToken ct) => db.WopiLocks.FirstOrDefaultAsync(l => l.Id == itemId, ct);

    public async Task<bool> TryAddWopiLockAsync(WopiLock wopiLock, CancellationToken ct)
    {
        db.WopiLocks.Add(wopiLock);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(wopiLock).State = EntityState.Detached;
            if (await db.WopiLocks.AsNoTracking().AnyAsync(l => l.Id == wopiLock.Id, ct)) return false; // another request locked it first
            throw;
        }
    }

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public async Task SaveMoveAsync(Item item, string oldPath, int oldDepth, CancellationToken ct)
    {
        // Everything below still has the old prefix in the database; rewrite it in memory and save it all at once.
        var below = await db.Items.Where(i => i.Path.StartsWith(oldPath) && i.Id != item.Id).ToListAsync(ct);
        foreach (var descendant in below) descendant.Rebase(oldPath, item.Path, item.Depth - oldDepth);
        await db.SaveChangesAsync(ct);
    }

    private IQueryable<Item> Below(Item folder)
    {
        var path = folder.Path;
        var id = folder.Id;
        return db.Items.Where(i => i.Path.StartsWith(path) && i.Id != id);
    }
}
