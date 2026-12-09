using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

/// <summary>
/// A tenant's placement as it applies: its own setting (<see cref="PlacementSetting"/>, in its database, set by a
/// platform admin) over the host's settings (<c>Storage:Tenants:{tenant}</c> over <c>Storage:Default</c>).
/// </summary>
public static class StoragePlacements
{
    /// <summary>The current tenant's placement.</summary>
    public static async Task<BlobPlacement> PlacementAsync(this IStorageStore store, StorageOptions options, string tenantId, CancellationToken ct) =>
        Merge(options.PlacementOf(tenantId), await store.PlacementSettingAsync(ct));

    /// <summary>
    /// The tenant's setting over the host's placement. A connection named by the setting brings its own bucket and prefix
    /// (a bucket of the host's connection means nothing on another one); otherwise each value falls back on its own.
    /// The quota: the setting's (0: no limit), else the host's. Version retention and tiers always come from the host.
    /// </summary>
    public static BlobPlacement Merge(BlobPlacement host, PlacementSetting? own)
    {
        if (own is null) return host;
        var connection = own.Connection ?? host.Connection;
        var sameConnection = own.Connection is null;
        return new BlobPlacement
        {
            Connection = connection,
            Bucket = own.Bucket ?? (sameConnection ? host.Bucket : null),
            Prefix = own.Prefix ?? (sameConnection ? host.Prefix : null),
            Quota = own.Quota ?? host.Quota,
            KeepVersions = host.KeepVersions,
            KeepVersionDays = host.KeepVersionDays,
            Cool = own.CoolConnection is null && own.CoolBucket is null ? host.Cool
                : new TierPlacement { Connection = own.CoolConnection ?? host.Cool?.Connection, Bucket = own.CoolBucket, Prefix = own.CoolPrefix },
            Archive = own.ArchiveConnection is null && own.ArchiveBucket is null ? host.Archive
                : new TierPlacement { Connection = own.ArchiveConnection ?? host.Archive?.Connection, Bucket = own.ArchiveBucket, Prefix = own.ArchivePrefix },
            Deep = own.DeepConnection is null && own.DeepBucket is null ? host.Deep
                : new TierPlacement { Connection = own.DeepConnection ?? host.Deep?.Connection, Bucket = own.DeepBucket, Prefix = own.DeepPrefix }
        };
    }
}
