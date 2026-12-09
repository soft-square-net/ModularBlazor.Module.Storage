using Microsoft.EntityFrameworkCore;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.UseCases.Costs;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Costs;

/// <summary><see cref="ICostStore"/> on the request's <see cref="StorageDbContext"/>.</summary>
internal sealed class CostStore(StorageDbContext db) : ICostStore
{
    public async Task<IReadOnlyList<PriceEntry>> PricesAsync(CancellationToken ct) =>
        await db.PriceEntries.OrderBy(p => p.Provider).ThenBy(p => p.Tier).ToListAsync(ct);

    public void Add<T>(T entity) where T : class => db.Add(entity);

    public void Remove<T>(T entity) where T : class => db.Remove(entity);

    public Task<bool> HasSnapshotAsync(int day, CancellationToken ct) => db.UsageSnapshots.AsNoTracking().AnyAsync(s => s.Day == day, ct);

    public async Task<IReadOnlyList<VersionFacts>> VersionsAfterAsync(Guid? after, int take, CancellationToken ct)
    {
        var files = db.Items.AsNoTracking().Where(i => i.Kind == ItemKind.File);
        if (after is { } last) files = files.Where(i => i.Id.CompareTo(last) > 0);
        var page = await files.OrderBy(i => i.Id).Take(take)
            .Select(i => new { i.Id, i.ParentId, Versions = i.Versions.Select(v => new { v.BlobKey, v.Size }).ToList() }).ToListAsync(ct);
        return [.. page.SelectMany(f => f.Versions.Select(v => new VersionFacts(f.Id, f.ParentId, v.BlobKey, v.Size)))];
    }

    public async Task ReplaceSnapshotAsync(int day, IReadOnlyList<UsageSnapshot> rows, int keepFrom, CancellationToken ct)
    {
        await db.UsageSnapshots.Where(s => s.Day == day || s.Day < keepFrom).ExecuteDeleteAsync(ct);
        db.UsageSnapshots.AddRange(rows);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<UsageSnapshot>> SnapshotsAsync(int fromDay, int toDay, SnapshotScope kind, CancellationToken ct) =>
        await db.UsageSnapshots.AsNoTracking().Where(s => s.Day >= fromDay && s.Day <= toDay && s.ScopeKind == kind).ToListAsync(ct);

    public async Task<(int First, int Last)?> SnapshotRangeAsync(CancellationToken ct)
    {
        if (!await db.UsageSnapshots.AnyAsync(ct)) return null;
        return (await db.UsageSnapshots.MinAsync(s => s.Day, ct), await db.UsageSnapshots.MaxAsync(s => s.Day, ct));
    }

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
