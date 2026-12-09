using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

/// <summary>A folder's own placement (see <see cref="FolderPlacement"/>), and the folder it is set on (<see cref="FolderId"/>; the one asked about may be below it).</summary>
public sealed record FolderPlacementDto(Guid Id, Guid FolderId, string Connection, string? Bucket, string? Prefix,
    string? CoolConnection, string? CoolBucket, string? CoolPrefix, string? ArchiveConnection, string? ArchiveBucket, string? ArchivePrefix,
    DateTimeOffset UpdatedAt, string UpdatedBy)
{
    public string? DeepConnection { get; init; }
    public string? DeepBucket { get; init; }
    public string? DeepPrefix { get; init; }

    public static FolderPlacementDto From(FolderPlacement p) => new(p.Id, p.FolderId, p.Connection, p.Bucket, p.Prefix,
        p.CoolConnection, p.CoolBucket, p.CoolPrefix, p.ArchiveConnection, p.ArchiveBucket, p.ArchivePrefix, p.UpdatedAt, p.UpdatedBy)
    {
        DeepConnection = p.DeepConnection, DeepBucket = p.DeepBucket, DeepPrefix = p.DeepPrefix
    };
}

/// <summary>What a folder asks for: where its blobs go, and optionally its Cool and Archive tiers.</summary>
public sealed record FolderPlacementSpec(string Connection, string? Bucket, string? Prefix,
    string? CoolConnection = null, string? CoolBucket = null, string? CoolPrefix = null,
    string? ArchiveConnection = null, string? ArchiveBucket = null, string? ArchivePrefix = null,
    string? DeepConnection = null, string? DeepBucket = null, string? DeepPrefix = null);

public static class FolderPlacements
{
    /// <summary>The placement a folder placement stands for: its own connection, bucket, prefix and tiers.</summary>
    public static BlobPlacement ToPlacement(this FolderPlacement p) => new()
    {
        Connection = p.Connection, Bucket = p.Bucket, Prefix = p.Prefix,
        Cool = p.CoolConnection is null && p.CoolBucket is null ? null : new TierPlacement { Connection = p.CoolConnection ?? p.Connection, Bucket = p.CoolBucket, Prefix = p.CoolPrefix },
        Archive = p.ArchiveConnection is null && p.ArchiveBucket is null ? null : new TierPlacement { Connection = p.ArchiveConnection ?? p.Connection, Bucket = p.ArchiveBucket, Prefix = p.ArchivePrefix },
        Deep = p.DeepConnection is null && p.DeepBucket is null ? null : new TierPlacement { Connection = p.DeepConnection ?? p.Connection, Bucket = p.DeepBucket, Prefix = p.DeepPrefix }
    };

    /// <summary>The tenant's placement with the folder placement's where blobs go, tiers included; the quota and the version retention stay the tenant's.</summary>
    public static BlobPlacement Over(BlobPlacement tenant, FolderPlacement folder)
    {
        var own = folder.ToPlacement();
        own.Quota = tenant.Quota;
        own.KeepVersions = tenant.KeepVersions;
        own.KeepVersionDays = tenant.KeepVersionDays;
        return own;
    }

    /// <summary>The nearest folder placement of a chain of folders (item last), or null.</summary>
    public static async Task<FolderPlacement?> NearestAsync(IStorageStore store, IReadOnlyList<Item> chain, CancellationToken ct)
    {
        var ids = chain.Where(i => i.IsFolder).Select(i => i.Id).ToArray();
        if (ids.Length == 0) return null;
        var placements = await store.FolderPlacementsAsync(ids, ct);
        if (placements.Count == 0) return null;
        var depth = chain.Select((item, index) => (item.Id, index)).ToDictionary(x => x.Id, x => x.index);
        return placements.OrderByDescending(p => depth.GetValueOrDefault(p.FolderId, -1)).First();
    }

    /// <summary>Where new blobs of the folder at the end of <paramref name="chain"/> go: its nearest folder placement over the tenant's, else the tenant's.</summary>
    public static async Task<(BlobPlacement Placement, Guid? PlacementId)> ResolveAsync(IStorageStore store, StorageOptions options, string tenantId,
        IReadOnlyList<Item> chain, CancellationToken ct)
    {
        var tenant = await store.PlacementAsync(options, tenantId, ct);
        return await NearestAsync(store, chain, ct) is { } folder ? (Over(tenant, folder), folder.Id) : (tenant, null);
    }

    /// <summary>The placement blobs written under <paramref name="placementId"/> follow (null id: the tenant's).</summary>
    public static async Task<BlobPlacement?> OfBlobAsync(IStorageStore store, BlobPlacement tenant, Guid? placementId, CancellationToken ct)
    {
        if (placementId is null) return tenant;
        return await store.FolderPlacementAsync(placementId.Value, ct) is { } folder ? Over(tenant, folder) : null;
    }
}

/// <summary>A folder's placement: its own, or the nearest above it (what the Explorer's Properties tab shows).</summary>
public sealed record GetFolderPlacementQuery(Guid FolderId) : IQuery<Result<FolderPlacementDto>>;

public sealed class GetFolderPlacementHandler(IStorageStore store, ItemAccess access) : IQueryHandler<GetFolderPlacementQuery, Result<FolderPlacementDto>>
{
    public async ValueTask<Result<FolderPlacementDto>> Handle(GetFolderPlacementQuery query, CancellationToken ct)
    {
        var folder = await access.ReachAsync(query.FolderId, StorageRights.Read, ct);
        if (!folder.IsSuccess) return folder.As<FolderPlacementDto>();
        if (!folder.Value.Item.IsFolder) return Result<FolderPlacementDto>.Invalid(new ValidationError("Only a folder has a placement."));
        return await FolderPlacements.NearestAsync(store, folder.Value.Chain, ct) is { } placement
            ? FolderPlacementDto.From(placement)
            : Result<FolderPlacementDto>.NotFound("The folder uses the tenant's placement.");
    }
}

/// <summary>
/// Sets where a folder's new blobs go. Needs <c>storage.connections</c> (or a platform admin): it chooses a connection. The
/// connection must exist for the tenant. Files already there stay where they are; only new ones follow.
/// </summary>
public sealed record SetFolderPlacementCommand(Guid FolderId, FolderPlacementSpec Spec) : ICommand<Result<FolderPlacementDto>>;

public sealed class SetFolderPlacementHandler(IStorageStore store, IBlobStores stores, StorageCaller caller) : ICommandHandler<SetFolderPlacementCommand, Result<FolderPlacementDto>>
{
    public async ValueTask<Result<FolderPlacementDto>> Handle(SetFolderPlacementCommand command, CancellationToken ct)
    {
        if (!await FolderPlacementRights.MayChooseAsync(caller, ct)) return Result<FolderPlacementDto>.Forbidden(StorageMessages.Denied);
        var chain = await store.ChainAsync(command.FolderId, ct);
        if (chain is null || chain.Any(i => i.IsDeleted)) return Result<FolderPlacementDto>.NotFound(StorageMessages.NotFound);
        var folder = chain[^1];
        if (!folder.IsFolder) return Result<FolderPlacementDto>.Invalid(new ValidationError("Only a folder has a placement."));
        if (folder.Role is not (FolderRole.Normal or FolderRole.Collection))
            return Result<FolderPlacementDto>.Invalid(new ValidationError($"'{folder.Name}' is a system folder: set the tenant's placement instead."));

        var now = caller.Now;
        var by = caller.UserId;
        var old = await store.FolderPlacementOfFolderAsync(folder.Id, ct);
        var before = old is null ? "none" : Describe(old);
        var spec = command.Spec;
        try
        {
            var problem = FolderPlacementRights.Problem(stores, spec);
            if (problem is not null) return Result<FolderPlacementDto>.Invalid(new ValidationError(problem));
            if (old is null)
            {
                old = FolderPlacement.Create(folder.Id, spec.Connection, spec.Bucket, spec.Prefix, by, now);
                store.Add(old);
            }
            else old.Set(spec.Connection, spec.Bucket, spec.Prefix, by, now);
            old.SetTier(StorageTier.Cool, spec.CoolConnection, spec.CoolBucket, spec.CoolPrefix, by, now);
            old.SetTier(StorageTier.Archive, spec.ArchiveConnection, spec.ArchiveBucket, spec.ArchivePrefix, by, now);
            old.SetTier(StorageTier.Deep, spec.DeepConnection, spec.DeepBucket, spec.DeepPrefix, by, now);
        }
        catch (DomainException e)
        {
            return Result<FolderPlacementDto>.Invalid(new ValidationError(e.Message));
        }
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.FolderPlacementChanged, folder.Id, ItemKind.Folder, folder.Name, folder.ParentId, null, by, now,
            $"{before} -> {Describe(old)}")));
        await store.SaveAsync(ct);
        return FolderPlacementDto.From(old);
    }

    private static string Describe(FolderPlacement p) => $"{p.Connection}|{p.Bucket}|{p.Prefix}";
}

/// <summary>
/// Removes a folder's own placement (its new files follow the tenant's again). Refused while blobs were written under it: they keep
/// their location, and the placement is what tells their tiers where to go.
/// </summary>
public sealed record RemoveFolderPlacementCommand(Guid FolderId) : ICommand<Result>;

public sealed class RemoveFolderPlacementHandler(IStorageStore store, StorageCaller caller) : ICommandHandler<RemoveFolderPlacementCommand, Result>
{
    public async ValueTask<Result> Handle(RemoveFolderPlacementCommand command, CancellationToken ct)
    {
        if (!await FolderPlacementRights.MayChooseAsync(caller, ct)) return Result.Forbidden(StorageMessages.Denied);
        var placement = await store.FolderPlacementOfFolderAsync(command.FolderId, ct);
        if (placement is null) return Result.NotFound("The folder has no placement of its own.");
        if (await store.AnyBlobUnderPlacementAsync(placement.Id, ct))
            return Result.Conflict("Files were written under this placement: they keep its location, so it cannot be removed. Change it instead.");
        var chain = await store.ChainAsync(command.FolderId, ct);
        store.Remove(placement);
        var folder = chain?[^1];
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.FolderPlacementChanged, command.FolderId, ItemKind.Folder, folder?.Name ?? "", folder?.ParentId, null,
            caller.UserId, caller.Now, $"{placement.Connection}|{placement.Bucket}|{placement.Prefix} -> none")));
        await store.SaveAsync(ct);
        return Result.Success();
    }
}

internal static class FolderPlacementRights
{
    /// <summary>Choosing where bytes go chooses a connection: the connection managers and platform admins (never while acting; those permissions are blocked then).</summary>
    public static async Task<bool> MayChooseAsync(StorageCaller caller, CancellationToken ct) =>
        await caller.HasPermissionAsync(StoragePermissions.Connections, ct) || await caller.HasPermissionAsync(PlatformPermissions.ModulesManage, ct);

    /// <summary>Why the spec cannot be used (a connection that does not exist, a tier that is the same place as Hot), or null.</summary>
    public static string? Problem(IBlobStores stores, FolderPlacementSpec spec)
    {
        var tiers = new (StorageTier Tier, string? Connection)[]
        {
            (StorageTier.Hot, spec.Connection), (StorageTier.Cool, spec.CoolConnection), (StorageTier.Archive, spec.ArchiveConnection), (StorageTier.Deep, spec.DeepConnection)
        };
        foreach (var (tier, name) in tiers)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (name.Trim().Equals(BlobLocations.LocalDisk, StringComparison.OrdinalIgnoreCase)) continue;
            if (stores.OriginOf(name.Trim()) == ConnectionOrigin.None) return $"There is no storage connection named '{name.Trim()}'.";
            if (Core.CostAggregate.ProviderTiers.Problem(stores.ProviderOf(name.Trim()), tier, stores.StorageClassOf(name.Trim())) is { } problem) return problem;
        }
        return null;
    }
}
