using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Costs;

/// <summary>
/// Which unit and which collection a folder is charged to, the way the usage counters do it (the reconcile job): a folder bound to a
/// unit, else a home folder's owner's primary unit, else the parent's; the collection is the nearest <c>Collection</c> folder above.
/// Loads the folders once; one resolver serves one run.
/// </summary>
public sealed class FolderScopes(IQuotaStore quotas, IUnitTree tree)
{
    public async Task<Resolver> LoadAsync(CancellationToken ct) => new(tree, (await quotas.FoldersAsync(ct)).ToDictionary(f => f.Id));

    public sealed class Resolver(IUnitTree tree, IReadOnlyDictionary<Guid, FolderFacts> folders)
    {
        private readonly Dictionary<Guid, Guid?> _units = [];
        private readonly Dictionary<Guid, Guid?> _collections = [];
        private readonly Dictionary<string, Guid?> _primary = new(StringComparer.Ordinal);

        public async Task<Guid?> UnitOfAsync(Guid? folderId, CancellationToken ct)
        {
            if (folderId is not { } id || !folders.TryGetValue(id, out var f)) return null;
            if (_units.TryGetValue(id, out var known)) return known;
            Guid? unit;
            if (f.UnitId is { } own) unit = own;
            else if (f.Role == FolderRole.Home)
            {
                if (!_primary.TryGetValue(f.OwnerId, out unit)) _primary[f.OwnerId] = unit = await tree.PrimaryUnitOfAsync(f.OwnerId, ct);
            }
            else unit = await UnitOfAsync(f.ParentId, ct);
            return _units[id] = unit;
        }

        public Guid? CollectionOf(Guid? folderId)
        {
            if (folderId is not { } id || !folders.TryGetValue(id, out var f)) return null;
            if (_collections.TryGetValue(id, out var known)) return known;
            return _collections[id] = f.Role == FolderRole.Collection ? f.Id : CollectionOf(f.ParentId);
        }
    }
}

/// <summary>The tenant's price table over the placeholders: a row of the tenant wins, a missing one falls back to <see cref="PriceDefaults"/>.</summary>
public sealed class PriceBook(ICostStore costs)
{
    public sealed record Row(string Provider, StorageTier Tier, PriceRow Prices, string Currency, bool IsPlaceholder, string? Note, DateTimeOffset? UpdatedAt, string? UpdatedBy);

    public async Task<IReadOnlyList<Row>> LoadAsync(CancellationToken ct)
    {
        var own = (await costs.PricesAsync(ct)).ToDictionary(p => (p.Provider, p.Tier));
        var currency = own.Values.Select(p => p.Currency).FirstOrDefault() ?? PriceDefaults.Currency;
        var rows = new List<Row>();
        foreach (var provider in PriceProviders.All)
            foreach (var tier in Enum.GetValues<StorageTier>())
            {
                if (own.TryGetValue((provider, tier), out var p))
                    rows.Add(new Row(provider, tier, new PriceRow(p.StoragePerGbMonth, p.RestoreBulkPerGb, p.RestoreStandardPerGb, p.RestoreExpeditedPerGb, p.RestoreRequestsPer1000),
                        p.Currency, false, p.Note, p.UpdatedAt, p.UpdatedBy));
                else if (PriceDefaults.Rows.FirstOrDefault(d => d.Provider == provider && d.Tier == tier) is { Provider: not null } d)
                    rows.Add(new Row(provider, tier, new PriceRow(d.Storage, d.Bulk, d.Standard, d.Expedited, d.Requests), currency, true, null, null, null));
            }
        return rows;
    }
}

// ---- The usage snapshot --------------------------------------------------------------------------------------------------------

/// <summary>
/// Once a day, writes the day's picture of what the tenant, each unit and each collection keeps in each tier at each provider (the
/// logical size of every version, the recycle bin included, as the usage counters count), for the cost report. Safe to run twice
/// (the day's rows are replaced). Needs no caller; run by the processor.
/// </summary>
public sealed class UsageSnapshotJob(ICostStore costs, IStorageStore store, IBlobStores stores, FolderScopes scopes, IOptions<StorageOptions> options, TimeProvider clock,
    ILoggerFactory loggers)
{
    private const int Page = 500;
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.UsageSnapshot");

    /// <returns>Whether a snapshot was taken (false: already taken today, or turned off).</returns>
    public async Task<bool> RunAsync(bool force, CancellationToken ct)
    {
        if (!options.Value.Costs.Snapshots) return false;
        var now = clock.GetUtcNow();
        var day = UsageSnapshot.DayOf(now);
        if (!force && await costs.HasSnapshotAsync(day, ct)) return false;

        var folders = await scopes.LoadAsync(ct);
        var providers = new Dictionary<string, string>(StringComparer.Ordinal);
        string ProviderOf(string location)
        {
            if (!providers.TryGetValue(location, out var provider))
                providers[location] = provider = stores.ProviderOf(BlobLocations.Parse(location).Connection);
            return provider;
        }

        var totals = new Dictionary<(SnapshotScope Kind, string Id, StorageTier Tier, string Provider), (long Bytes, long Objects)>();
        void Add(SnapshotScope kind, string id, StorageTier tier, string provider, long bytes)
        {
            var key = (kind, id, tier, provider);
            var t = totals.GetValueOrDefault(key);
            totals[key] = (t.Bytes + bytes, t.Objects + 1);
        }

        Guid? after = null;
        while (true)
        {
            var versions = await costs.VersionsAfterAsync(after, Page, ct);
            if (versions.Count == 0) break;
            var blobs = (await store.BlobsAsync([.. versions.Select(v => v.BlobKey).Distinct()], ct)).ToDictionary(b => b.Id);
            foreach (var v in versions)
            {
                // A version without a blob record is from before locations: Hot, on the module's disk.
                blobs.TryGetValue(v.BlobKey, out var blob);
                var tier = blob?.Tier ?? StorageTier.Hot;
                var provider = ProviderOf(blob?.Location ?? "");
                Add(SnapshotScope.Tenant, "tenant", tier, provider, v.Size);
                if (await folders.UnitOfAsync(v.ParentId, ct) is { } unit) Add(SnapshotScope.Unit, unit.ToString("N"), tier, provider, v.Size);
                if (folders.CollectionOf(v.ParentId) is { } collection) Add(SnapshotScope.Collection, collection.ToString("N"), tier, provider, v.Size);
            }
            after = versions[^1].FileId;
            if (versions.Count < Page) break;
        }

        var rows = totals.Select(t => UsageSnapshot.Create(day, t.Key.Kind, t.Key.Id, t.Key.Tier, t.Key.Provider, t.Value.Bytes, t.Value.Objects, now)).ToList();
        var keepFrom = UsageSnapshot.DayOf(now.AddDays(-Math.Max(31, options.Value.Costs.KeepDays)));
        await costs.ReplaceSnapshotAsync(day, rows, keepFrom, ct);
        _log.LogInformation("Storage: usage snapshot of {Day}: {Rows} rows.", day, rows.Count);
        return true;
    }
}

// ---- Prices --------------------------------------------------------------------------------------------------------------------

public sealed record PriceDto(string Provider, StorageTier Tier, decimal StoragePerGbMonth, decimal RestoreBulkPerGb, decimal RestoreStandardPerGb,
    decimal RestoreExpeditedPerGb, decimal RestoreRequestsPer1000, string? Note, bool IsPlaceholder, DateTimeOffset? UpdatedAt, string? UpdatedBy);

/// <summary>The price table as it applies: the tenant's rows over the placeholders (every provider and tier has a row), and which of the tiers each provider has.</summary>
public sealed record PriceTableDto(string Currency, bool AnyPlaceholder, string Notice, IReadOnlyList<PriceDto> Prices, IReadOnlyList<ProviderTiersDto> Providers);

public sealed record TierOptionDto(StorageTier Tier, IReadOnlyList<string> Classes, bool NeedsRestore, string Note);

public sealed record ProviderTiersDto(string Provider, IReadOnlyList<TierOptionDto> Tiers);

public static class CostMessages
{
    public const string PlaceholderNotice = "Prices marked as placeholders are round example numbers, not quotes of any provider and not current. Enter your own from your contract or invoice; reports are estimates.";
}

public sealed record GetPricesQuery : IQuery<Result<PriceTableDto>>;

public sealed class GetPricesHandler(PriceBook book, StorageCaller caller) : IQueryHandler<GetPricesQuery, Result<PriceTableDto>>
{
    public async ValueTask<Result<PriceTableDto>> Handle(GetPricesQuery query, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct) && !await caller.ManagesLifecycleAsync(ct)) return Result<PriceTableDto>.Forbidden(StorageMessages.Denied);
        return Table(await book.LoadAsync(ct));
    }

    internal static PriceTableDto Table(IReadOnlyList<PriceBook.Row> rows) => new(
        rows.Count == 0 ? PriceDefaults.Currency : rows[0].Currency, rows.Any(r => r.IsPlaceholder), CostMessages.PlaceholderNotice,
        [.. rows.Select(r => new PriceDto(r.Provider, r.Tier, r.Prices.StoragePerGbMonth, r.Prices.RestoreBulkPerGb, r.Prices.RestoreStandardPerGb, r.Prices.RestoreExpeditedPerGb,
            r.Prices.RestoreRequestsPer1000, r.Note, r.IsPlaceholder, r.UpdatedAt, r.UpdatedBy))],
        Providers());

    internal static IReadOnlyList<ProviderTiersDto> Providers() =>
        [.. PriceProviders.All.Select(p => new ProviderTiersDto(p, [.. ProviderTiers.For(p).Select(o => new TierOptionDto(o.Tier, o.Classes, o.NeedsRestore, o.Note))]))];
}

/// <summary>What a provider offers, without prices (the connection wizard and the tier pickers).</summary>
public sealed record GetProviderTiersQuery : IQuery<Result<IReadOnlyList<ProviderTiersDto>>>;

public sealed class GetProviderTiersHandler : IQueryHandler<GetProviderTiersQuery, Result<IReadOnlyList<ProviderTiersDto>>>
{
    public ValueTask<Result<IReadOnlyList<ProviderTiersDto>>> Handle(GetProviderTiersQuery query, CancellationToken ct) =>
        ValueTask.FromResult(Result<IReadOnlyList<ProviderTiersDto>>.Success(GetPricesHandler.Providers()));
}

public sealed record PriceInput(string Provider, StorageTier Tier, decimal StoragePerGbMonth, decimal RestoreBulkPerGb, decimal RestoreStandardPerGb,
    decimal RestoreExpeditedPerGb, decimal RestoreRequestsPer1000, string? Note);

/// <summary>Saves rows of the price table (one currency for the whole table): <c>storage.admin</c>.</summary>
public sealed record SetPricesCommand(string Currency, IReadOnlyList<PriceInput> Prices) : ICommand<Result<PriceTableDto>>;

public sealed class SetPricesHandler(ICostStore costs, PriceBook book, StorageCaller caller, TimeProvider clock) : ICommandHandler<SetPricesCommand, Result<PriceTableDto>>
{
    public async ValueTask<Result<PriceTableDto>> Handle(SetPricesCommand command, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct)) return Result<PriceTableDto>.Forbidden(StorageMessages.Denied);
        if (command.Prices.Count == 0) return Result<PriceTableDto>.Invalid(new ValidationError("There are no prices to save."));
        var now = clock.GetUtcNow();
        var by = caller.UserId;
        try
        {
            var own = (await costs.PricesAsync(ct)).ToDictionary(p => (p.Provider, p.Tier));
            foreach (var input in command.Prices)
            {
                var provider = PriceProviders.Normalize(input.Provider);
                if (own.TryGetValue((provider, input.Tier), out var entry))
                    entry.Set(provider, input.Tier, command.Currency, input.StoragePerGbMonth, input.RestoreBulkPerGb, input.RestoreStandardPerGb, input.RestoreExpeditedPerGb,
                        input.RestoreRequestsPer1000, input.Note, by, now);
                else
                {
                    entry = PriceEntry.Create(provider, input.Tier, command.Currency, input.StoragePerGbMonth, input.RestoreBulkPerGb, input.RestoreStandardPerGb,
                        input.RestoreExpeditedPerGb, input.RestoreRequestsPer1000, input.Note, by, now);
                    costs.Add(entry);
                    own[(provider, input.Tier)] = entry;
                }
            }
            // One currency for the table: rows saved earlier follow the new one (the prices are the tenant's to convert).
            foreach (var entry in own.Values.Where(e => !e.Currency.Equals(command.Currency.Trim(), StringComparison.OrdinalIgnoreCase)))
                entry.Set(entry.Provider, entry.Tier, command.Currency, entry.StoragePerGbMonth, entry.RestoreBulkPerGb, entry.RestoreStandardPerGb, entry.RestoreExpeditedPerGb,
                    entry.RestoreRequestsPer1000, entry.Note, by, now);
            await costs.SaveAsync(ct);
        }
        catch (DomainException e)
        {
            return Result<PriceTableDto>.Invalid(new ValidationError(e.Message));
        }
        return GetPricesHandler.Table(await book.LoadAsync(ct));
    }
}

/// <summary>Goes back to the placeholder for one provider and tier (removes the tenant's row): <c>storage.admin</c>.</summary>
public sealed record ResetPriceCommand(string Provider, StorageTier Tier) : ICommand<Result<PriceTableDto>>;

public sealed class ResetPriceHandler(ICostStore costs, PriceBook book, StorageCaller caller) : ICommandHandler<ResetPriceCommand, Result<PriceTableDto>>
{
    public async ValueTask<Result<PriceTableDto>> Handle(ResetPriceCommand command, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct)) return Result<PriceTableDto>.Forbidden(StorageMessages.Denied);
        var provider = PriceProviders.Normalize(command.Provider);
        var entry = (await costs.PricesAsync(ct)).FirstOrDefault(p => p.Provider == provider && p.Tier == command.Tier);
        if (entry is not null)
        {
            costs.Remove(entry);
            await costs.SaveAsync(ct);
        }
        return GetPricesHandler.Table(await book.LoadAsync(ct));
    }
}

// ---- The report ----------------------------------------------------------------------------------------------------------------

public sealed record TierCostDto(StorageTier Tier, string Provider, decimal AverageGb, decimal Cost, bool Priced);

/// <param name="ScopeId">"tenant", or the unit's / collection's id (N format); <paramref name="Label"/> is its name when it is known.</param>
public sealed record CostLineDto(string ScopeId, string Label, IReadOnlyList<TierCostDto> Tiers, decimal Storage, int Restores, decimal RestoredGb, decimal Restore, decimal Total);

/// <param name="Month">yyyy-MM.</param>
/// <param name="By">tenant, unit or collection.</param>
/// <param name="DaysCovered">The days of the month the numbers stand on: a month in progress is cost to date; days before the first snapshot are not guessed.</param>
public sealed record CostReportDto(string Month, string By, string Currency, bool PricesArePlaceholders, string Notice, int DaysCovered, int DaysInMonth,
    decimal Total, IReadOnlyList<CostLineDto> Lines, IReadOnlyList<string> Unpriced, IReadOnlyList<string> Notes);

/// <summary>
/// The month's estimated cost per tenant, unit or collection: bytes per tier from the daily snapshots (GB-month, averaged over the
/// month) times the tenant's price table, plus the restores that month. <c>storage.admin</c> or <c>storage.lifecycle</c>.
/// </summary>
public sealed record GetCostReportQuery(string Month, string By) : IQuery<Result<CostReportDto>>;

public sealed class GetCostReportHandler(ICostStore costs, PriceBook book, IStorageStore store, IUnitTree tree, StorageCaller caller, TimeProvider clock)
    : IQueryHandler<GetCostReportQuery, Result<CostReportDto>>
{
    public async ValueTask<Result<CostReportDto>> Handle(GetCostReportQuery query, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct) && !await caller.ManagesLifecycleAsync(ct)) return Result<CostReportDto>.Forbidden(StorageMessages.Denied);
        if (!DateTime.TryParseExact(query.Month, "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var month))
            return Result<CostReportDto>.Invalid(new ValidationError("The month is yyyy-MM."));
        var by = (query.By ?? "tenant").Trim().ToLowerInvariant();
        SnapshotScope kind;
        switch (by)
        {
            case "tenant": kind = SnapshotScope.Tenant; break;
            case "unit": kind = SnapshotScope.Unit; break;
            case "collection": kind = SnapshotScope.Collection; break;
            default: return Result<CostReportDto>.Invalid(new ValidationError("Report by tenant, unit or collection."));
        }

        var rows = await book.LoadAsync(ct);
        var used = new HashSet<(string, StorageTier)>();
        var prices = rows.ToDictionary(r => (r.Provider, r.Tier));
        PriceRow? Price(string provider, StorageTier tier)
        {
            if (!prices.TryGetValue((provider, tier), out var row)) return null;
            if (row.IsPlaceholder) used.Add((provider, tier));
            return row.Prices;
        }

        var monthStart = new DateTimeOffset(month.Year, month.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var firstDay = month.Year * 10000 + month.Month * 100 + 1;
        var lastDay = month.Year * 10000 + month.Month * 100 + DateTime.DaysInMonth(month.Year, month.Month);
        var snapshots = await costs.SnapshotsAsync(firstDay, lastDay, kind, ct);
        var usage = snapshots.Select(s => new DayUsage(s.Day, s.ScopeId, s.Tier, s.Provider, s.Bytes)).ToList();

        var restores = new List<RestoreUse>();
        foreach (var r in await store.RestoresStartedAsync(monthStart, monthStart.AddMonths(1), ct))
        {
            var scope = kind switch { SnapshotScope.Tenant => "tenant", SnapshotScope.Unit => r.UnitId?.ToString("N"), _ => r.CollectionId?.ToString("N") };
            if (scope is not null) restores.Add(new RestoreUse(scope, r.Provider, r.Speed, r.Size));
        }

        var result = CostCalculator.Compute(month.Year, month.Month, usage, restores, Price, UsageSnapshot.DayOf(clock.GetUtcNow()));
        var labels = await LabelsAsync(kind, result.Lines.Select(l => l.ScopeId), ct);
        var notes = new List<string>
        {
            "Sizes are the logical bytes of every version, the recycle bin included until purged; shared bytes are counted by each file that uses them.",
            "A GB is 2^30 bytes. Reads, writes, egress and the provider's own fees are not measured and are not in the report."
        };
        if (result.DaysCovered == 0) notes.Add("There is no usage snapshot for this month yet: the processor takes one a day (or run it now).");
        else if (result.DaysCovered < result.DaysInMonth) notes.Add($"{result.DaysCovered} of {result.DaysInMonth} days are covered: cost to date.");
        var currency = rows.Count == 0 ? PriceDefaults.Currency : rows[0].Currency;
        return new CostReportDto(query.Month, by, currency, used.Count > 0, CostMessages.PlaceholderNotice, result.DaysCovered, result.DaysInMonth, result.Total,
            [.. result.Lines.Select(l => new CostLineDto(l.ScopeId, labels.GetValueOrDefault(l.ScopeId, l.ScopeId == "tenant" ? "Tenant" : l.ScopeId),
                [.. l.Tiers.Select(t => new TierCostDto(t.Tier, t.Provider, t.AverageGb, t.Cost, t.Priced))], l.Storage, l.Restores, l.RestoredGb, l.Restore, l.Total))
                .OrderByDescending(l => l.Total).ThenBy(l => l.Label, StringComparer.CurrentCultureIgnoreCase)],
            result.Unpriced, notes);
    }

    private async Task<Dictionary<string, string>> LabelsAsync(SnapshotScope kind, IEnumerable<string> ids, CancellationToken ct)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (kind == SnapshotScope.Unit)
            foreach (var unit in await tree.ListAsync(ct)) labels[unit.Id.ToString("N")] = unit.Name;
        else if (kind == SnapshotScope.Collection)
        {
            var guids = ids.Select(i => Guid.TryParseExact(i, "N", out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
            foreach (var folder in await store.ItemsAsync(guids, ct)) labels[folder.Id.ToString("N")] = folder.Name;
        }
        return labels;
    }
}

/// <summary>Takes today's usage snapshot now (the processor does it once a day): <c>storage.admin</c>.</summary>
public sealed record TakeSnapshotCommand : ICommand<Result<bool>>;

public sealed class TakeSnapshotHandler(UsageSnapshotJob job, StorageCaller caller) : ICommandHandler<TakeSnapshotCommand, Result<bool>>
{
    public async ValueTask<Result<bool>> Handle(TakeSnapshotCommand command, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct)) return Result<bool>.Forbidden(StorageMessages.Denied);
        return await job.RunAsync(force: true, ct);
    }
}
