using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;

/// <summary>One scope's bytes in a tier at a provider on a snapshot day.</summary>
public sealed record DayUsage(int Day, string ScopeId, StorageTier Tier, string Provider, long Bytes);

/// <summary>A restore the provider accepted in the month, attributed to a scope by the caller.</summary>
public sealed record RestoreUse(string ScopeId, string Provider, RestoreSpeed Speed, long Size);

/// <summary>The prices of one provider and tier (see <see cref="PriceEntry"/>).</summary>
public sealed record PriceRow(decimal StoragePerGbMonth, decimal RestoreBulkPerGb = 0, decimal RestoreStandardPerGb = 0, decimal RestoreExpeditedPerGb = 0,
    decimal RestoreRequestsPer1000 = 0)
{
    public decimal RestorePerGb(RestoreSpeed speed) => speed switch
    {
        RestoreSpeed.Bulk => RestoreBulkPerGb,
        RestoreSpeed.Expedited => RestoreExpeditedPerGb,
        _ => RestoreStandardPerGb
    };
}

/// <summary>What a scope's bytes in one tier at one provider cost in the month.</summary>
public sealed record TierCost(StorageTier Tier, string Provider, decimal AverageGb, decimal Cost, bool Priced);

/// <summary>One scope's month: storage by tier, restores, and the total.</summary>
public sealed record CostLine(string ScopeId, IReadOnlyList<TierCost> Tiers, decimal Storage, int Restores, decimal RestoredGb, decimal Restore, decimal Total);

/// <param name="DaysCovered">Calendar days of the month the figures stand on (days from the first snapshot up to the cap).</param>
/// <param name="Unpriced">Provider/tier pairs that had bytes or restores but no price row (counted as zero).</param>
public sealed record CostResult(IReadOnlyList<CostLine> Lines, decimal Total, int DaysCovered, int DaysInMonth, IReadOnlyList<string> Unpriced);

/// <summary>
/// The monthly cost maths, pure. Storage: for each calendar day of the month, a scope's bytes are the ones of the latest snapshot
/// day on or before it (a day without a snapshot carries the last one forward; days before the first snapshot or after
/// <c>coverThrough</c> are not counted), so a month's GB-month is the sum of the days' GB divided by the number of days in the
/// month: a file kept for half the month costs half a month. Restores: each restore the provider accepted costs its size in GB
/// times the per-GB price of its speed, plus one request. A GB is 2^30 bytes. These are estimates from the tenant's own price
/// table; reads, writes and egress are not measured and are not in them.
/// </summary>
public static class CostCalculator
{
    public const double BytesPerGb = 1024d * 1024 * 1024;

    public static CostResult Compute(int year, int month, IReadOnlyList<DayUsage> usage, IReadOnlyList<RestoreUse> restores,
        Func<string, StorageTier, PriceRow?> price, int? coverThrough = null)
    {
        var daysInMonth = DateTime.DaysInMonth(year, month);
        var monthKey = year * 10000 + month * 100;
        var last = coverThrough is { } cap ? Math.Min(cap, monthKey + daysInMonth) : monthKey + daysInMonth;

        var snapshotDays = usage.Select(u => u.Day).Where(d => d >= monthKey + 1 && d <= monthKey + daysInMonth).Distinct().Order().ToList();
        var byDay = usage.GroupBy(u => u.Day).ToDictionary(g => g.Key, g => g.ToList());
        var unpriced = new SortedSet<string>(StringComparer.Ordinal);

        // For every calendar day covered: the snapshot day that stands for it.
        var covered = new List<(int Day, int Snapshot)>();
        for (var d = 1; d <= daysInMonth; d++)
        {
            var day = monthKey + d;
            if (day > last) break;
            var snapshot = snapshotDays.LastOrDefault(s => s <= day);
            if (snapshot == 0) continue;
            covered.Add((day, snapshot));
        }

        // Sum of GB over covered days, per (scope, tier, provider).
        var gbDays = new Dictionary<(string Scope, StorageTier Tier, string Provider), double>();
        foreach (var (_, snapshot) in covered)
            foreach (var row in byDay[snapshot])
            {
                var key = (row.ScopeId, row.Tier, row.Provider);
                gbDays[key] = gbDays.GetValueOrDefault(key) + row.Bytes / BytesPerGb;
            }

        var scopes = gbDays.Keys.Select(k => k.Scope).Concat(restores.Select(r => r.ScopeId)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var lines = new List<CostLine>();
        foreach (var scope in scopes)
        {
            var tiers = new List<TierCost>();
            foreach (var (key, sum) in gbDays.Where(g => g.Key.Scope == scope).OrderBy(g => g.Key.Provider, StringComparer.Ordinal).ThenBy(g => g.Key.Tier))
            {
                var average = sum / daysInMonth; // GB-months
                var row = price(key.Provider, key.Tier);
                if (row is null) unpriced.Add($"{key.Provider}/{key.Tier}");
                var cost = row is null ? 0m : Round((decimal)average * row.StoragePerGbMonth);
                tiers.Add(new TierCost(key.Tier, key.Provider, Round((decimal)average), cost, row is not null));
            }

            var mine = restores.Where(r => r.ScopeId == scope).ToList();
            decimal restoreCost = 0, restoredGb = 0;
            foreach (var r in mine)
            {
                var gb = (decimal)(r.Size / BytesPerGb);
                restoredGb += gb;
                var row = price(r.Provider, StorageTier.Deep);
                if (row is null) { unpriced.Add($"{r.Provider}/{StorageTier.Deep}"); continue; }
                restoreCost += gb * row.RestorePerGb(r.Speed) + row.RestoreRequestsPer1000 / 1000m;
            }
            var storage = tiers.Sum(t => t.Cost);
            lines.Add(new CostLine(scope, tiers, storage, mine.Count, Round(restoredGb), Round(restoreCost), Round(storage + restoreCost)));
        }
        return new CostResult(lines, lines.Sum(l => l.Total), covered.Count, daysInMonth, [.. unpriced]);
    }

    /// <summary>What one restore of <paramref name="size"/> bytes costs at <paramref name="row"/>: its GB at the speed's price, plus a request.</summary>
    public static decimal EstimateRestore(long size, RestoreSpeed speed, PriceRow row) =>
        Round((decimal)(size / BytesPerGb) * row.RestorePerGb(speed) + row.RestoreRequestsPer1000 / 1000m);

    private static decimal Round(decimal value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);
}
