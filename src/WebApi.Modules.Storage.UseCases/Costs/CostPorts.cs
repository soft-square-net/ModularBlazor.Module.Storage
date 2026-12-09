using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Costs;

/// <summary>A file version as the snapshot job needs it.</summary>
public sealed record VersionFacts(Guid FileId, Guid? ParentId, string BlobKey, long Size);

/// <summary>The price table and the usage snapshots (the current tenant's database).</summary>
public interface ICostStore
{
    /// <summary>The tenant's own price rows, tracked.</summary>
    Task<IReadOnlyList<PriceEntry>> PricesAsync(CancellationToken ct);

    void Add<T>(T entity) where T : class;

    void Remove<T>(T entity) where T : class;

    /// <summary>Whether a snapshot of this day (yyyyMMdd) exists.</summary>
    Task<bool> HasSnapshotAsync(int day, CancellationToken ct);

    /// <summary>The next <paramref name="take"/> file versions (files in or out of the recycle bin) after file <paramref name="after"/>, by file id.</summary>
    Task<IReadOnlyList<VersionFacts>> VersionsAfterAsync(Guid? after, int take, CancellationToken ct);

    /// <summary>Replaces the snapshot of <paramref name="day"/> with these rows, and drops snapshots older than <paramref name="keepFrom"/>.</summary>
    Task ReplaceSnapshotAsync(int day, IReadOnlyList<UsageSnapshot> rows, int keepFrom, CancellationToken ct);

    /// <summary>The snapshots of the days [<paramref name="fromDay"/>, <paramref name="toDay"/>] for one kind of scope, not tracked.</summary>
    Task<IReadOnlyList<UsageSnapshot>> SnapshotsAsync(int fromDay, int toDay, SnapshotScope kind, CancellationToken ct);

    /// <summary>The first and last snapshot day, or null when none was taken.</summary>
    Task<(int First, int Last)?> SnapshotRangeAsync(CancellationToken ct);

    Task SaveAsync(CancellationToken ct);
}
