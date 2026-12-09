using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

/// <summary>What one reconcile run found.</summary>
public sealed record QuotaRunDto(DateTimeOffset At, string By, bool Corrected, long Versions, long Bytes, int Drifted, IReadOnlyList<string> Detail)
{
    public static QuotaRunDto From(QuotaReconcileRun r) =>
        new(r.At, r.By, r.Fixed, r.VersionsCounted, r.BytesCounted, r.Drifted, r.Detail.Split('\n', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>
/// Recounts every counter from the items (decision D16: the logical size of every version, the recycle bin included until
/// purged) and the open uploads, and compares it with what the counters hold. A report-only run changes nothing; a
/// corrected run sets the counters to the count. Counters are first made by a corrected run, before any limit is enforced.
/// Writes that happen while it counts can make a counter off by their size until the next run.
/// </summary>
public sealed class QuotaReconciler(IQuotaStore quotas, QuotaLedger ledger, IUnitTree tree, TimeProvider clock)
{
    private const int Page = 500;

    public async Task<QuotaReconcileRun> RunAsync(bool correct, string by, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var folders = (await quotas.FoldersAsync(ct)).ToDictionary(f => f.Id);
        var folderUnit = new Dictionary<Guid, Guid?>();
        var primary = new Dictionary<string, Guid?>();
        async Task<Guid?> UnitOfFolder(Guid? id)
        {
            if (id is not { } folderId || !folders.TryGetValue(folderId, out var f)) return null;
            if (folderUnit.TryGetValue(folderId, out var known)) return known;
            Guid? unit;
            if (f.UnitId is { } own) unit = own;
            else if (f.Role == FolderRole.Home)
            {
                if (!primary.TryGetValue(f.OwnerId, out unit)) primary[f.OwnerId] = unit = await tree.PrimaryUnitOfAsync(f.OwnerId, ct);
            }
            else unit = await UnitOfFolder(f.ParentId);
            return folderUnit[folderId] = unit;
        }

        var picture = await ledger.PictureAsync(ct);
        var chains = new Dictionary<Guid?, QuotaLedger.Chain>();
        async Task<QuotaLedger.Chain> ChainOf(Guid? unit, string user)
        {
            if (!chains.TryGetValue(unit, out var c)) chains[unit] = c = await ledger.ChainAsync(new ChargePoint(unit, ""), picture, ct);
            return c with { UserScope = QuotaScopes.User(user) };
        }

        var tallies = new Dictionary<string, Tally>();
        void Add(string scope, long used, long pending, long files) =>
            tallies[scope] = tallies.TryGetValue(scope, out var t) ? new Tally(t.Used + used, t.Pending + pending, t.Files + files) : new Tally(used, pending, files);

        long versions = 0, bytes = 0;
        Guid? after = null;
        while (true)
        {
            var files = await quotas.FilesAfterAsync(after, Page, ct);
            foreach (var file in files)
            {
                var unit = await UnitOfFolder(file.ParentId);
                foreach (var (size, by2) in file.Versions)
                {
                    var chain = await ChainOf(unit, by2);
                    foreach (var scope in chain.All) Add(scope, size, 0, 1);
                    versions++;
                    bytes += size;
                }
            }
            if (files.Count < Page) break;
            after = files[^1].Id;
        }
        foreach (var upload in await quotas.OpenUploadsAsync(ct))
            foreach (var scope in (await ChainOf(upload.UnitId, upload.By)).All) Add(scope, 0, upload.Size, 0);

        var kept = picture.Nodes.Keys.Concat(tallies.Keys).Distinct().ToList();
        var drift = new List<string>();
        foreach (var scope in kept.Concat((await quotas.CountersAsync(ct)).Select(c => c.Scope)).Distinct().Order())
        {
            var counter = picture.Counter(scope);
            var counted = tallies.GetValueOrDefault(scope);
            var had = new Tally(counter?.Used ?? 0, counter?.Pending ?? 0, counter?.Files ?? 0);
            if (counted != had) drift.Add($"{scope}: counted {counted.Used:N0} bytes in {counted.Files:N0} versions (+{counted.Pending:N0} pending), kept {had.Used:N0} in {had.Files:N0} (+{had.Pending:N0})");
        }
        if (correct) await quotas.ReplaceCountersAsync(tallies, now, ct);

        var run = QuotaReconcileRun.Create(correct, versions, bytes, drift, by, now);
        await quotas.AddRunAsync(run, ct);
        return run;
    }
}
