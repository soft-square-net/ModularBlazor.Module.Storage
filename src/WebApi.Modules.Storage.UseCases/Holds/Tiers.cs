using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Holds;

/// <summary>Where a file's bytes are: the tier of each version's blob, and a move under way.</summary>
public sealed record FileTierDto(Guid ItemId, int Version, StorageTier Tier, StorageTier? Moving)
{
    /// <summary>The bytes are in an archive class: reading them needs a restore request (<c>POST /restores</c>).</summary>
    public bool RestoreRequired { get; init; }

    /// <summary>While a restored copy can be read: until when (null otherwise).</summary>
    public DateTimeOffset? RestoredUntil { get; init; }
}

/// <summary>The tiers a tenant can use: Hot always, Cool and Archive when their placements are configured.</summary>
public sealed record TiersDto(IReadOnlyList<StorageTier> Available);

public sealed record GetTiersQuery : IQuery<Result<TiersDto>>;

public sealed class GetTiersHandler(IStorageStore store, ITenantContext tenant, IOptions<StorageOptions> options) : IQueryHandler<GetTiersQuery, Result<TiersDto>>
{
    public async ValueTask<Result<TiersDto>> Handle(GetTiersQuery query, CancellationToken ct)
    {
        var placement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        var tiers = Enum.GetValues<StorageTier>().Where(t => placement.LocationOf(t) is not null).ToList();
        return Result<TiersDto>.Success(new TiersDto(tiers));
    }
}

/// <summary>A file's tiers, by version (newest first): readers of the file, and lifecycle callers.</summary>
public sealed record GetFileTiersQuery(Guid ItemId) : IQuery<Result<IReadOnlyList<FileTierDto>>>;

public sealed class GetFileTiersHandler(IStorageStore store, ItemAccess access, StorageCaller caller)
    : IQueryHandler<GetFileTiersQuery, Result<IReadOnlyList<FileTierDto>>>
{
    public async ValueTask<Result<IReadOnlyList<FileTierDto>>> Handle(GetFileTiersQuery query, CancellationToken ct)
    {
        Item file;
        if (await caller.ManagesLifecycleAsync(ct))
        {
            var chain = await store.ChainAsync(query.ItemId, ct);
            if (chain is null) return Result<IReadOnlyList<FileTierDto>>.NotFound(StorageMessages.NotFound);
            file = chain[^1];
        }
        else
        {
            var reached = await access.ReachAsync(query.ItemId, StorageRights.ReadAttributes, ct);
            if (!reached.IsSuccess) return reached.As<IReadOnlyList<FileTierDto>>();
            file = reached.Value.Item;
        }
        if (file.IsFolder) return Result<IReadOnlyList<FileTierDto>>.Invalid(new ValidationError("A folder has no bytes."));
        var blobs = (await store.BlobsAsync(file.Versions.Select(v => v.BlobKey).Distinct().ToArray(), ct)).ToDictionary(b => b.Id);
        var now = caller.Now;
        var restored = new Dictionary<string, DateTimeOffset?>();
        foreach (var blob in blobs.Values.Where(b => b.RestoreRequired))
            restored[blob.Id] = (await store.ActiveRestoresOfBlobAsync(blob.Id, ct)).Where(r => r.IsReadable(now)).Max(r => r.AvailableUntil);
        return file.Versions.OrderByDescending(v => v.Number)
            .Select(v => blobs.TryGetValue(v.BlobKey, out var b)
                ? new FileTierDto(file.Id, v.Number, b.Tier, b.TargetTier) { RestoreRequired = b.RestoreRequired, RestoredUntil = restored.GetValueOrDefault(b.Id) }
                : new FileTierDto(file.Id, v.Number, StorageTier.Hot, null))
            .ToList();
    }
}

/// <summary>
/// Moves files' bytes (every version, or only the current one) to a tier: <c>storage.lifecycle</c> or a Storage admin.
/// The move is asked for here and done by the processor in the background (copy, switch, delete the old copy), so the
/// files stay readable throughout. Copies of a file share its bytes, so they move with it. Asking for the tier the bytes
/// are in cancels a move not done yet.
/// </summary>
public sealed record SetTierCommand(IReadOnlyList<Guid> ItemIds, StorageTier Tier, bool CurrentVersionOnly = false) : ICommand<Result<BatchResult>>;

public sealed class SetTierHandler(IStorageStore store, StorageCaller caller, ITenantContext tenant, IOptions<StorageOptions> options, IStorageWork work,
    IBlobStores stores) : ICommandHandler<SetTierCommand, Result<BatchResult>>
{
    public async ValueTask<Result<BatchResult>> Handle(SetTierCommand command, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct)) return Result<BatchResult>.Forbidden(StorageMessages.Denied);
        var tenantPlacement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        // Files of a collection with a placement of its own use that placement's tiers; the tenant's tier may not exist at all for them.
        if (tenantPlacement.LocationOf(command.Tier) is null && !await store.AnyFolderPlacementWithTierAsync(command.Tier, ct))
            return Result<BatchResult>.Invalid(new ValidationError($"The {command.Tier} tier is not configured for this tenant."));

        var done = new List<ItemDto>();
        var failed = new List<BatchFailure>();
        var asked = false;
        foreach (var id in command.ItemIds.Distinct())
        {
            var chain = await store.ChainAsync(id, ct);
            var file = chain?[^1];
            if (file is null || chain!.Any(i => i.IsDeleted)) { failed.Add(new BatchFailure(id, StorageMessages.NotFound)); continue; }
            if (file.IsFolder) { failed.Add(new BatchFailure(id, "A folder has no bytes: move its files.")); continue; }
            var versions = command.CurrentVersionOnly ? [file.Current!] : file.Versions;
            var unplaced = false;
            string? refused = null;
            var asking = new List<Blob>();
            foreach (var blob in await store.BlobsAsync(versions.Select(v => v.BlobKey).Distinct().ToArray(), ct))
            {
                var placement = await FolderPlacements.OfBlobAsync(store, tenantPlacement, blob.PlacementId, ct);
                if (placement?.LocationOf(command.Tier) is not { } target) { unplaced = true; continue; }
                refused ??= await DeepRules.ProblemAsync(store, stores, blob, command.Tier, target, caller.Now, ct);
                asking.Add(blob);
            }
            if (unplaced) { failed.Add(new BatchFailure(id, $"The {command.Tier} tier is not configured for where this file is kept.")); continue; }
            if (refused is not null) { failed.Add(new BatchFailure(id, refused)); continue; }
            foreach (var blob in asking) asked |= blob.RequestTier(command.Tier);
            done.Add(ItemDto.From(file, StorageRights.None));
        }
        await store.SaveAsync(ct);
        if (asked) work.Notify(tenant.Required.Id);
        return new BatchResult(done, failed);
    }
}

/// <summary>
/// The processor's tier step: copies the bytes (and the thumbnail) of blobs waiting for a move to their tier's
/// location, switches the blob there, then deletes the old copy. A move whose tier is no longer configured is dropped.
/// A failed copy is tried again next round; nothing is read from the new place until the switch is saved.
/// </summary>
public sealed class TierMover(IStorageStore store, IBlobStores stores, ITenantContext tenant, IOptions<StorageOptions> options, TimeProvider clock,
    ILoggerFactory loggers)
{
    public const int Batch = 20;
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.TierMover");

    /// <returns>How many blobs moved.</returns>
    public async Task<int> MoveAsync(CancellationToken ct)
    {
        var tenantPlacement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        var moved = 0;
        foreach (var blob in await store.BlobsToMoveAsync(Batch, ct))
        {
            var tier = blob.TargetTier!.Value;
            var target = (await FolderPlacements.OfBlobAsync(store, tenantPlacement, blob.PlacementId, ct))?.LocationOf(tier);
            if (target is null)
            {
                _log.LogWarning("Storage: the {Tier} tier is not configured any more; blob {Blob} stays where it is.", tier, blob.Id);
                blob.RequestTier(blob.Tier);
                await store.SaveAsync(ct);
                continue;
            }
            var source = blob.Location ?? "";
            var restoreRequired = tier == StorageTier.Deep && DeepRules.NeedsRestore(stores, target);
            if (target == source)
            {
                blob.MovedTo(target, tier, clock.GetUtcNow(), restoreRequired); // the same place under another name: nothing to copy
                await NoteAsync(blob, ct);
                moved++;
                continue;
            }
            try
            {
                var from = stores.Get(source);
                var to = stores.Get(target);
                if (blob.RestoreRequired && (await from.GetRestoreAsync(blob.Id, ct)).State is ObjectRestoreState.Archived or ObjectRestoreState.InProgress)
                {
                    // The restored copy went before the mover came: the move waits for a new restore.
                    _log.LogInformation("Storage: blob {Blob} is archived and not restored; its move to the {Tier} tier waits for a restore.", blob.Id, tier);
                    continue;
                }
                await CopyAsync(from, to, blob.Id, "application/octet-stream", ct);
                if (blob.Thumbnail == ThumbnailState.Ready) await CopyAsync(from, to, blob.ThumbnailKey, "image/webp", ct);
                blob.MovedTo(target, tier, clock.GetUtcNow(), restoreRequired);
                await NoteAsync(blob, ct);
                moved++;
                try
                {
                    await from.DeleteAsync(blob.Id, ct);
                    if (blob.Thumbnail == ThumbnailState.Ready) await from.DeleteAsync(blob.ThumbnailKey, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogWarning(e, "Storage: blob {Blob} moved to {Tier}, but its old copy in '{Location}' could not be deleted.", blob.Id, tier, source);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogWarning(e, "Storage: could not move blob {Blob} to the {Tier} tier; trying again next round.", blob.Id, tier);
            }
        }
        return moved;
    }

    /// <summary>Saves the switch, with a <c>file.tiered</c> event for each file whose current version these bytes are.</summary>
    private async Task NoteAsync(Blob blob, CancellationToken ct)
    {
        foreach (var file in await store.FilesWithBlobAsync(blob.Id, ct))
            if (file.Current?.BlobKey == blob.Id) file.Noted(StorageEventTypes.Tiered, "system", clock.GetUtcNow(), blob.Tier.ToString());
        await store.SaveAsync(ct);
    }

    private static async Task CopyAsync(IBlobStore from, IBlobStore to, string key, string contentType, CancellationToken ct)
    {
        var content = await from.OpenAsync(key, ct) ?? throw new InvalidOperationException($"The bytes of '{key}' are missing from their store.");
        await using var stream = content.Stream;
        await BlobWrites.PutAsync(to, key, contentType, stream, content.Length, ct);
    }
}

/// <summary>What moving bytes into or out of the Deep tier needs.</summary>
public static class DeepRules
{
    /// <summary>Whether objects written to this location need a restore before they are read (the connection's class is GLACIER or DEEP_ARCHIVE).</summary>
    public static bool NeedsRestore(IBlobStores stores, string location) =>
        !string.IsNullOrEmpty(location) && Core.CostAggregate.ProviderTiers.ClassNeedsRestore(stores.StorageClassOf(BlobLocations.Parse(location).Connection));

    /// <summary>
    /// Why a blob cannot be moved to <paramref name="tier"/> at <paramref name="target"/> now, or null: a connection with an archive class
    /// serves the Deep tier only; bytes go to Deep only once scanned (the scanner could not read them there); bytes in an archive
    /// class leave it only while a restored copy can be read.
    /// </summary>
    public static async Task<string?> ProblemAsync(IStorageStore store, IBlobStores stores, Blob blob, StorageTier tier, string target, DateTimeOffset now, CancellationToken ct)
    {
        if (tier != StorageTier.Deep && NeedsRestore(stores, target))
            return $"The {tier} tier is on a connection whose storage class must be restored before it is read: only the Deep tier can use it.";
        if (tier == StorageTier.Deep && NeedsRestore(stores, target) && (blob.Scan != ScanStatus.Clean || blob.Thumbnail == ThumbnailState.Pending))
            return "The file is still being checked: move it to the Deep tier when it has been scanned.";
        if (blob.RestoreRequired && tier != StorageTier.Deep && !await store.HasReadableRestoreAsync(blob.Id, now, ct))
            return "The file is in the Deep tier: request a restore first, then move it while the restored copy is available.";
        return null;
    }
}
