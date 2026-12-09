namespace soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;

/// <summary>
/// What a scope uses: the logical size of every version of every file charged to it, the recycle bin included (until
/// purged), plus the bytes of uploads under way (<see cref="Pending"/>, reserved when the upload starts so two parallel
/// uploads cannot both pass). A node's counter covers the whole subtree: a write adds to the counters of every node on
/// its chain. Changed by increments in the database (never read, add, write back), and recomputed by the reconcile job.
/// </summary>
public sealed class UsageCounter : ITenantOwned
{
    private UsageCounter() { } // EF Core

    public Guid Id { get; private set; }
    public string TenantId { get; set; } = "";
    public string Scope { get; private set; } = "";
    public long Used { get; private set; }
    public long Pending { get; private set; }
    /// <summary>File versions counted in <see cref="Used"/>.</summary>
    public long Files { get; private set; }
    /// <summary>The highest alert already announced (0: none, 1..n: warning levels, 100 and up: over the limit), so an event goes out once.</summary>
    public int Announced { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static UsageCounter Create(string scope, DateTimeOffset now) =>
        new() { Id = Guid.CreateVersion7(now), Scope = scope, UpdatedAt = now };

    /// <summary>The reconcile job's count replaces what was kept.</summary>
    public void Recount(long used, long pending, long files, DateTimeOffset now)
    {
        Used = used;
        Pending = pending;
        Files = files;
        UpdatedAt = now;
    }
}

/// <summary>
/// One run of the reconcile job: it recomputes every counter from the items and compares. In report mode nothing is
/// changed; in fix mode the counters are set to what was counted. The latest runs are the Quotas page's report.
/// </summary>
public sealed class QuotaReconcileRun : AggregateRoot<Guid>, ITenantOwned
{
    public const int DetailLength = 1800;

    private QuotaReconcileRun() { } // EF Core

    public string TenantId { get; set; } = "";
    public DateTimeOffset At { get; private set; }
    public string By { get; private set; } = "";
    /// <summary>True: the counters were corrected; false: report only.</summary>
    public bool Fixed { get; private set; }
    public long VersionsCounted { get; private set; }
    public long BytesCounted { get; private set; }
    /// <summary>Scopes whose counters were off (or had none).</summary>
    public int Drifted { get; private set; }
    /// <summary>The worst ones: <c>scope: counted vs kept</c>, one per line (cut to <see cref="DetailLength"/>).</summary>
    public string Detail { get; private set; } = "";

    public static QuotaReconcileRun Create(bool fix, long versions, long bytes, IReadOnlyList<string> drift, string by, DateTimeOffset now)
    {
        var detail = string.Join('\n', drift.Take(40));
        return new QuotaReconcileRun
        {
            Id = Guid.CreateVersion7(now), At = now, By = by.Length > 128 ? by[..128] : by, Fixed = fix, VersionsCounted = versions, BytesCounted = bytes,
            Drifted = drift.Count, Detail = detail.Length > DetailLength ? detail[..DetailLength] : detail
        };
    }
}
