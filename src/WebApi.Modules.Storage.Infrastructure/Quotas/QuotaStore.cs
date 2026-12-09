using Microsoft.EntityFrameworkCore;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Quotas;

/// <summary>
/// <see cref="IQuotaStore"/> on the request's <see cref="StorageDbContext"/>. Counters change with one SQL update each
/// (<c>Used = Used + n</c>, and a reservation only <c>WHERE Used + Pending + n &lt;= limit</c>): two requests cannot both
/// pass the same limit, and neither loses the other's bytes.
/// </summary>
internal sealed class QuotaStore(StorageDbContext db, TimeProvider clock) : IQuotaStore
{
    private const int KeepRuns = 20;

    public async Task<IReadOnlyList<QuotaNode>> NodesAsync(CancellationToken ct) =>
        await db.QuotaNodes.AsNoTracking().OrderBy(n => n.Scope).ToListAsync(ct);

    public async Task<IReadOnlyList<QuotaNode>> TrackedNodesAsync(CancellationToken ct) =>
        await db.QuotaNodes.OrderBy(n => n.Scope).ToListAsync(ct);

    public async Task<IReadOnlyList<Item>> FoldersBoundToAsync(Guid unitId, CancellationToken ct) =>
        await db.Items.Where(i => i.Kind == ItemKind.Folder && i.UnitId == unitId).ToListAsync(ct);

    public Task<QuotaNode?> NodeAsync(string scope, CancellationToken ct) => db.QuotaNodes.FirstOrDefaultAsync(n => n.Scope == scope, ct);

    public async Task<IReadOnlyList<UsageCounter>> CountersAsync(CancellationToken ct) =>
        await db.UsageCounters.AsNoTracking().ToListAsync(ct);

    public async Task EnsureCountersAsync(IReadOnlyCollection<string> scopes, CancellationToken ct)
    {
        var wanted = scopes.Distinct().ToList();
        var have = (await db.UsageCounters.AsNoTracking().Where(c => wanted.Contains(c.Scope)).Select(c => c.Scope).ToListAsync(ct)).ToHashSet();
        foreach (var scope in wanted.Where(s => !have.Contains(s)))
        {
            var counter = UsageCounter.Create(scope, clock.GetUtcNow());
            db.UsageCounters.Add(counter);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // Another request made it first.
                db.Entry(counter).State = EntityState.Detached;
                if (!await db.UsageCounters.AsNoTracking().AnyAsync(c => c.Scope == scope, ct)) throw;
            }
        }
    }

    public async Task<bool> TryReserveAsync(string scope, long bytes, long? ceiling, CancellationToken ct)
    {
        var counters = db.UsageCounters.Where(c => c.Scope == scope);
        if (ceiling is { } limit) counters = counters.Where(c => c.Used + c.Pending + bytes <= limit);
        return await counters.ExecuteUpdateAsync(s => s.SetProperty(c => c.Pending, c => c.Pending + bytes), ct) > 0;
    }

    public async Task AddAsync(string scope, long used, long pending, long files, CancellationToken ct) =>
        await db.UsageCounters.Where(c => c.Scope == scope).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Used, c => c.Used + used < 0 ? 0 : c.Used + used)
            .SetProperty(c => c.Pending, c => c.Pending + pending < 0 ? 0 : c.Pending + pending)
            .SetProperty(c => c.Files, c => c.Files + files < 0 ? 0 : c.Files + files), ct);

    public async Task<bool> TryChargeAsync(string scope, long bytes, long files, long? ceiling, CancellationToken ct)
    {
        var counters = db.UsageCounters.Where(c => c.Scope == scope);
        if (ceiling is { } limit) counters = counters.Where(c => c.Used + c.Pending + bytes <= limit);
        return await counters.ExecuteUpdateAsync(s => s.SetProperty(c => c.Used, c => c.Used + bytes).SetProperty(c => c.Files, c => c.Files + files), ct) > 0;
    }

    public async Task SetAnnouncedAsync(string scope, int level, CancellationToken ct) =>
        await db.UsageCounters.Where(c => c.Scope == scope).ExecuteUpdateAsync(s => s.SetProperty(c => c.Announced, level), ct);

    public async Task ReplaceCountersAsync(IReadOnlyDictionary<string, Tally> tallies, DateTimeOffset now, CancellationToken ct)
    {
        var existing = await db.UsageCounters.ToListAsync(ct);
        foreach (var counter in existing)
        {
            var t = tallies.GetValueOrDefault(counter.Scope);
            counter.Recount(t.Used, t.Pending, t.Files, now);
        }
        var have = existing.Select(c => c.Scope).ToHashSet();
        foreach (var (scope, t) in tallies.Where(t => !have.Contains(t.Key)))
        {
            var counter = UsageCounter.Create(scope, now);
            counter.Recount(t.Used, t.Pending, t.Files, now);
            db.UsageCounters.Add(counter);
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<FolderFacts>> FoldersAsync(CancellationToken ct) =>
        await db.Items.AsNoTracking().Where(i => i.Kind == ItemKind.Folder).Select(i => new FolderFacts(i.Id, i.ParentId, i.UnitId, i.Role, i.OwnerId)).ToListAsync(ct);

    public async Task<IReadOnlyList<FileFacts>> FilesAfterAsync(Guid? after, int take, CancellationToken ct)
    {
        var files = db.Items.AsNoTracking().Where(i => i.Kind == ItemKind.File);
        if (after is { } last) files = files.Where(i => i.Id.CompareTo(last) > 0);
        var page = await files.OrderBy(i => i.Id).Take(take)
            .Select(i => new { i.Id, i.ParentId, Versions = i.Versions.Select(v => new { v.Size, v.CreatedBy }).ToList() }).ToListAsync(ct);
        return [.. page.Select(f => new FileFacts(f.Id, f.ParentId, [.. f.Versions.Select(v => (v.Size, v.CreatedBy))]))];
    }

    public async Task<IReadOnlyList<UploadFacts>> OpenUploadsAsync(CancellationToken ct) =>
        await db.Uploads.AsNoTracking().Select(u => new UploadFacts(u.UnitId, u.CreatedBy, u.Size)).ToListAsync(ct);

    public Task<QuotaReconcileRun?> LatestRunAsync(bool correctedOnly, CancellationToken ct) =>
        db.QuotaRuns.AsNoTracking().Where(r => !correctedOnly || r.Fixed).OrderByDescending(r => r.At).FirstOrDefaultAsync(ct);

    public async Task AddRunAsync(QuotaReconcileRun run, CancellationToken ct)
    {
        db.QuotaRuns.Add(run);
        var older = await db.QuotaRuns.OrderByDescending(r => r.At).Skip(KeepRuns).ToListAsync(ct);
        var keep = await db.QuotaRuns.AsNoTracking().Where(r => r.Fixed).OrderByDescending(r => r.At).Select(r => r.Id).FirstOrDefaultAsync(ct);
        db.QuotaRuns.RemoveRange(older.Where(r => r.Id != keep));
        await db.SaveChangesAsync(ct);
    }

    public void Add<T>(T entity) where T : class => db.Add(entity);

    public void Remove<T>(T entity) where T : class => db.Remove(entity);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
