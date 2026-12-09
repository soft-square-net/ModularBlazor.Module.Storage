using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

/// <summary>A unit of the org tree, as the quota tree needs it.</summary>
public sealed record UnitInfo(Guid Id, Guid? ParentId, string Path, string Name);

/// <summary>
/// The tenant's org tree, read-only. Storage defines this small port instead of depending on Organization at load time:
/// the host wires it to Organization's unit directory (<c>Storage:Quotas:OrganizationApiBaseUrl</c>); without one the
/// tenant has no units, and quotas are the tenant's and the users' only.
/// </summary>
public interface IUnitTree
{
    /// <summary>The tenant's units (its root unit and everything below it), by path.</summary>
    Task<IReadOnlyList<UnitInfo>> ListAsync(CancellationToken ct);

    /// <summary>The unit a person belongs to first (their primary membership), or null.</summary>
    Task<Guid?> PrimaryUnitOfAsync(string userId, CancellationToken ct);
}

/// <summary>No org tree: everything is charged to the tenant.</summary>
public sealed class NoUnitTree : IUnitTree
{
    public Task<IReadOnlyList<UnitInfo>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<UnitInfo>>([]);

    public Task<Guid?> PrimaryUnitOfAsync(string userId, CancellationToken ct) => Task.FromResult<Guid?>(null);
}

/// <summary>A folder as the reconcile job needs it.</summary>
public sealed record FolderFacts(Guid Id, Guid? ParentId, Guid? UnitId, FolderRole Role, string OwnerId);

/// <summary>A file's versions: size and who made each.</summary>
public sealed record FileFacts(Guid Id, Guid? ParentId, IReadOnlyList<(long Size, string By)> Versions);

/// <summary>An upload under way and where its bytes are reserved.</summary>
public sealed record UploadFacts(Guid? UnitId, string By, long Size);

/// <summary>What a counter holds.</summary>
public readonly record struct Tally(long Used, long Pending, long Files);

/// <summary>
/// The quota tree's data (the current tenant's database). The counters change by increments in the database, never by
/// read, add and write back, so parallel requests cannot lose each other's bytes; a reservation is one conditional update.
/// </summary>
public interface IQuotaStore
{
    /// <summary>Every node, not tracked.</summary>
    Task<IReadOnlyList<QuotaNode>> NodesAsync(CancellationToken ct);

    /// <summary>Every node, tracked.</summary>
    Task<IReadOnlyList<QuotaNode>> TrackedNodesAsync(CancellationToken ct);

    /// <summary>The folders bound to a unit, tracked.</summary>
    Task<IReadOnlyList<Item>> FoldersBoundToAsync(Guid unitId, CancellationToken ct);

    /// <summary>The node of a scope, tracked; null when there is none.</summary>
    Task<QuotaNode?> NodeAsync(string scope, CancellationToken ct);

    /// <summary>Every counter, not tracked.</summary>
    Task<IReadOnlyList<UsageCounter>> CountersAsync(CancellationToken ct);

    /// <summary>Makes sure these scopes have a counter (two requests making one at once is fine).</summary>
    Task EnsureCountersAsync(IReadOnlyCollection<string> scopes, CancellationToken ct);

    /// <summary>Reserves <paramref name="bytes"/> as pending, only when use + pending + bytes stays within <paramref name="ceiling"/> (null: always).</summary>
    Task<bool> TryReserveAsync(string scope, long bytes, long? ceiling, CancellationToken ct);

    /// <summary>Adds to a counter (negative to take away; never below zero).</summary>
    Task AddAsync(string scope, long used, long pending, long files, CancellationToken ct);

    /// <summary>Adds <paramref name="bytes"/> of use only when use + pending + bytes stays within <paramref name="ceiling"/> (null: always).</summary>
    Task<bool> TryChargeAsync(string scope, long bytes, long files, long? ceiling, CancellationToken ct);

    Task SetAnnouncedAsync(string scope, int level, CancellationToken ct);

    /// <summary>Sets every counter to these values (the ones not named go to zero).</summary>
    Task ReplaceCountersAsync(IReadOnlyDictionary<string, Tally> tallies, DateTimeOffset now, CancellationToken ct);

    /// <summary>Every folder, in or out of the recycle bin.</summary>
    Task<IReadOnlyList<FolderFacts>> FoldersAsync(CancellationToken ct);

    /// <summary>The next <paramref name="take"/> files (in or out of the recycle bin) after <paramref name="after"/>, by id.</summary>
    Task<IReadOnlyList<FileFacts>> FilesAfterAsync(Guid? after, int take, CancellationToken ct);

    Task<IReadOnlyList<UploadFacts>> OpenUploadsAsync(CancellationToken ct);

    Task<QuotaReconcileRun?> LatestRunAsync(bool correctedOnly, CancellationToken ct);

    /// <summary>Records a run and keeps only the latest few.</summary>
    Task AddRunAsync(QuotaReconcileRun run, CancellationToken ct);

    void Add<T>(T entity) where T : class;

    void Remove<T>(T entity) where T : class;

    Task SaveAsync(CancellationToken ct);
}
