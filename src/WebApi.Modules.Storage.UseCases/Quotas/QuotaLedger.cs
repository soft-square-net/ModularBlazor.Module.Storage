using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

/// <summary>Where a write is charged: the unit of its folder (null: the tenant) and the person who writes.</summary>
public readonly record struct ChargePoint(Guid? UnitId, string UserId);

/// <summary>
/// One bar of the status bar or the Properties tab: a scope's use against its limit. <c>Name</c> is data (a unit's or a
/// person's name), empty for the caller when there is none; the client labels that bar and the tenant's by <c>Kind</c>.
/// </summary>
public sealed record QuotaBar(string Scope, string Name, QuotaKind Kind, long Used, long Pending, long? Limit, long? Remaining, int Level);

/// <summary><c>storage.quota-warning.v1</c> and <c>storage.quota-exceeded.v1</c>: a scope reached a warning level, or went over its limit.</summary>
public sealed record StorageQuotaAlert(string TenantId, string Scope, string Name, int Level, long? Limit, long Used, long Pending, DateTimeOffset At);

public static class QuotaIntegration
{
    public const string Warning = "storage.quota-warning.v1";
    public const string Exceeded = "storage.quota-exceeded.v1";
}

public static class QuotaMessages
{
    public static string Full(string name, long remaining, long? limit) =>
        $"{name} has {Sizes.Format(remaining)} left of {Sizes.Format(limit ?? 0)}; ask its manager.";

    public static string Full(QuotaRefusal refusal) => Full(refusal.Name, refusal.Remaining, refusal.Limit);
}

/// <summary>Sizes for messages: 12 MB, 4 TB.</summary>
public static class Sizes
{
    public static string Format(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double size = bytes;
        var i = 0;
        while (size >= 1024 && i < units.Length - 1) { size /= 1024; i++; }
        return $"{size.ToString(i == 0 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture)} {units[i]}";
    }
}

/// <summary>
/// The quota tree at work (scoped, one per request): resolves the chain of a write (the person, the unit of the folder,
/// the units above it, the tenant), checks it, and keeps the counters. Writes go through here: an upload reserves its bytes
/// when it starts and turns them into use when it completes; a copy, an office save or a restored version is checked and
/// charged at once; a purge or a pruned version gives the bytes back; a move between units transfers them.
/// Counters always follow the writes; the limits below the tenant's are refused only when the tenant enforces them
/// (<see cref="QuotaSettings.Enforce"/>, or the tenant's own choice), so a deployment starts in report-only mode.
/// </summary>
public sealed class QuotaLedger(IStorageStore store, IQuotaStore quotas, IUnitTree units, ITenantContext tenant, IOptions<StorageOptions> options,
    TimeProvider clock, ILoggerFactory loggers, IIntegrationEvents? events = null)
{
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.Quotas");
    private IReadOnlyList<UnitInfo>? _tree;

    /// <summary>The scopes a write is charged to, the person first, then the unit it is charged to up to the tenant.</summary>
    internal sealed record Chain(string UserScope, IReadOnlyList<string> UnitScopes)
    {
        public IEnumerable<string> All => UnitScopes.Prepend(UserScope);
    }

    /// <summary>The whole picture of one check: nodes, counters, limits.</summary>
    internal sealed class Picture(IReadOnlyDictionary<string, QuotaNode> nodes, IReadOnlyDictionary<string, UsageCounter> counters, long? tenantLimit, bool enforcing)
    {
        public IReadOnlyDictionary<string, QuotaNode> Nodes => nodes;
        public bool Enforcing => enforcing;
        public QuotaNode? Node(string scope) => nodes.GetValueOrDefault(scope);
        public long? TenantLimit => tenantLimit;
        public UsageCounter? Counter(string scope) => counters.GetValueOrDefault(scope);

        public QuotaFigures Figures(string scope, long? userLimit = null, string? userName = null)
        {
            var node = Node(scope);
            var counter = Counter(scope);
            var limit = scope == QuotaScopes.Tenant ? tenantLimit : QuotaScopes.IsUser(scope) ? userLimit : node?.Limit;
            var name = scope == QuotaScopes.Tenant ? "The tenant" : node?.Name is { Length: > 0 } n ? n : userName ?? scope;
            return new QuotaFigures(scope, name, limit, node?.Mode ?? QuotaMode.Allocated, node?.MayBorrow ?? false, counter?.Used ?? 0, counter?.Pending ?? 0);
        }

        public IReadOnlyList<QuotaFigures> ChildrenOf(string scope) =>
            [.. nodes.Values.Where(n => n.Kind == QuotaKind.Unit && n.ParentScope == scope).Select(n => Figures(n.Scope))];

        /// <summary>A user's limit: their own, else the nearest default up the chain (the unit first, the tenant last).</summary>
        public long? UserLimitOf(string userScope, Chain chain) =>
            QuotaRules.UserLimit(Node(userScope)?.Limit, chain.UnitScopes.Select(s => Node(s)?.DefaultUserLimit));
    }

    // ---- the picture ----

    internal async Task<IReadOnlyList<UnitInfo>> TreeAsync(CancellationToken ct) => _tree ??= await units.ListAsync(ct);

    internal async Task<Picture> PictureAsync(CancellationToken ct)
    {
        var nodes = (await quotas.NodesAsync(ct)).ToDictionary(n => n.Scope);
        var counters = (await quotas.CountersAsync(ct)).ToDictionary(c => c.Scope);
        var placement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        var enforcing = nodes.GetValueOrDefault(QuotaScopes.Tenant)?.Enforce ?? options.Value.Quotas.Enforce;
        return new Picture(nodes, counters, placement.Limit, enforcing);
    }

    /// <summary>The chain of a write: from the unit's own node (or the nearest unit above it with one) up to the tenant.</summary>
    internal async Task<Chain> ChainAsync(ChargePoint point, Picture picture, CancellationToken ct)
    {
        var scopes = new List<string>();
        var scope = await NodeScopeOfAsync(point.UnitId, picture, ct);
        while (scope is not null && scope != QuotaScopes.Tenant && !scopes.Contains(scope))
        {
            scopes.Add(scope);
            scope = picture.Node(scope)?.ParentScope;
        }
        scopes.Add(QuotaScopes.Tenant);
        return new Chain(QuotaScopes.User(point.UserId), scopes);
    }

    private async Task<string?> NodeScopeOfAsync(Guid? unitId, Picture picture, CancellationToken ct)
    {
        if (unitId is not { } id) return null;
        var own = QuotaScopes.Unit(id);
        if (picture.Node(own) is not null) return own;
        // A unit without a node of its own is charged to the nearest unit above it that has one.
        if ((await TreeAsync(ct)).FirstOrDefault(u => u.Id == id) is not { } unit) return null;
        foreach (var ancestor in PathIds(unit.Path).Reverse().Skip(1))
            if (picture.Node(QuotaScopes.Unit(ancestor)) is not null) return QuotaScopes.Unit(ancestor);
        return null;
    }

    public static IReadOnlyList<Guid> PathIds(string path) =>
        [.. path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => Guid.TryParseExact(s, "N", out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty)];

    private static QuotaRefusal? Refusal(Picture picture, Chain chain, long bytes)
    {
        var links = chain.UnitScopes.Select(s => new QuotaLink(picture.Figures(s), picture.Figures(s).Mode == QuotaMode.Allocated ? picture.ChildrenOf(s) : [])).ToList();
        var unit = QuotaRules.Check(links, bytes);
        if (unit is not null) return unit;
        var user = picture.Figures(chain.UserScope, picture.UserLimitOf(chain.UserScope, chain), UserName(picture, chain));
        return QuotaRules.Check([new QuotaLink(user, [])], bytes);
    }

    private static string UserName(Picture picture, Chain chain) => picture.Node(chain.UserScope)?.Name is { Length: > 0 } n ? n : "You";

    /// <summary>The limit a write must not pass at <paramref name="scope"/> atomically (null: the rules above decide, or no limit).</summary>
    private static long? Ceiling(Picture picture, Chain chain, string scope)
    {
        var figures = scope == chain.UserScope ? picture.Figures(scope, picture.UserLimitOf(scope, chain)) : picture.Figures(scope);
        if (figures.Limit is not { } limit) return null;
        var i = chain.UnitScopes.ToList().IndexOf(scope);
        var parent = i >= 0 && i + 1 < chain.UnitScopes.Count ? picture.Figures(chain.UnitScopes[i + 1]) : null;
        return figures.MayBorrow && parent is { Mode: QuotaMode.Allocated, Limit: not null } ? null : limit;
    }

    // ---- writes ----

    /// <summary>Reserves the bytes of an upload that starts: refuses (when enforcing) with the node that has no room.</summary>
    public async Task<Result> ReserveAsync(ChargePoint point, long bytes, CancellationToken ct)
    {
        var picture = await PictureAsync(ct);
        var chain = await ChainAsync(point, picture, ct);
        if (picture.Enforcing && bytes > 0 && Refusal(picture, chain, bytes) is { } refusal) return Result.Conflict(QuotaMessages.Full(refusal));

        await quotas.EnsureCountersAsync([.. chain.All], ct);
        var done = new List<string>();
        foreach (var scope in chain.All)
        {
            if (!await quotas.TryReserveAsync(scope, bytes, picture.Enforcing ? Ceiling(picture, chain, scope) : null, ct))
            {
                foreach (var d in done) await quotas.AddAsync(d, 0, -bytes, 0, ct);
                var f = picture.Figures(scope);
                var fresh = (await quotas.CountersAsync(ct)).FirstOrDefault(c => c.Scope == scope);
                return Result.Conflict(QuotaMessages.Full(f.Name, Math.Max(0, (f.Limit ?? 0) - (fresh?.Used ?? f.Used) - (fresh?.Pending ?? f.Pending)), f.Limit));
            }
            done.Add(scope);
        }
        await AnnounceAsync(picture, chain, ct);
        return Result.Success();
    }

    /// <summary>The upload completed: the reserved bytes are use now.</summary>
    public async Task CommitAsync(ChargePoint point, long bytes, CancellationToken ct)
    {
        var picture = await PictureAsync(ct);
        var chain = await ChainAsync(point, picture, ct);
        await quotas.EnsureCountersAsync([.. chain.All], ct);
        foreach (var scope in chain.All) await quotas.AddAsync(scope, bytes, -bytes, 1, ct);
        await AnnounceAsync(await PictureAsync(ct), chain, ct);
    }

    /// <summary>The upload was cancelled or expired: its reservation is given back.</summary>
    public async Task ReleaseAsync(ChargePoint point, long bytes, CancellationToken ct)
    {
        var picture = await PictureAsync(ct);
        var chain = await ChainAsync(point, picture, ct);
        foreach (var scope in chain.All) await quotas.AddAsync(scope, 0, -bytes, 0, ct);
    }

    /// <summary>A write with no upload before it (a copy, an office save, a restored version): checked and charged at once.</summary>
    public async Task<Result> ChargeAsync(ChargePoint point, long bytes, int versions, CancellationToken ct)
    {
        var picture = await PictureAsync(ct);
        var chain = await ChainAsync(point, picture, ct);
        if (picture.Enforcing && bytes > 0 && Refusal(picture, chain, bytes) is { } refusal) return Result.Conflict(QuotaMessages.Full(refusal));
        await quotas.EnsureCountersAsync([.. chain.All], ct);
        var done = new List<string>();
        foreach (var scope in chain.All)
        {
            if (!await quotas.TryChargeAsync(scope, bytes, versions, picture.Enforcing ? Ceiling(picture, chain, scope) : null, ct))
            {
                foreach (var d in done) await quotas.AddAsync(d, -bytes, 0, -versions, ct);
                var f = picture.Figures(scope);
                return Result.Conflict(QuotaMessages.Full(f.Name, f.Remaining ?? 0, f.Limit));
            }
            done.Add(scope);
        }
        await AnnounceAsync(await PictureAsync(ct), chain, ct);
        return Result.Success();
    }

    /// <summary>Bytes go away for good (a purge, a pruned or deleted version).</summary>
    public async Task UnchargeAsync(ChargePoint point, long bytes, int versions, CancellationToken ct)
    {
        if (bytes == 0 && versions == 0) return;
        var picture = await PictureAsync(ct);
        var chain = await ChainAsync(point, picture, ct);
        foreach (var scope in chain.All) await quotas.AddAsync(scope, -bytes, 0, -versions, ct);
        await AnnounceAsync(await PictureAsync(ct), chain, ct);
    }

    /// <summary>
    /// Files change units (moved into another unit's folder, or their folder was bound to a unit): the bytes leave the old
    /// unit's chain and join the new one's, only where the two differ. The new side must have room (when enforcing), unless
    /// <paramref name="force"/> (a Storage admin).
    /// </summary>
    public async Task<Result> TransferAsync(Guid? from, Guid? to, long bytes, int versions, bool force, CancellationToken ct)
    {
        if (from == to || bytes == 0 && versions == 0) return Result.Success();
        var picture = await PictureAsync(ct);
        var a = await ChainAsync(new ChargePoint(from, ""), picture, ct);
        var b = await ChainAsync(new ChargePoint(to, ""), picture, ct);
        var leaving = a.UnitScopes.Except(b.UnitScopes).ToList();
        var joining = b.UnitScopes.Except(a.UnitScopes).ToList();
        if (joining.Count == 0 && leaving.Count == 0) return Result.Success();

        if (picture.Enforcing && !force && bytes > 0)
        {
            var links = joining.Select(s => new QuotaLink(picture.Figures(s), picture.Figures(s).Mode == QuotaMode.Allocated ? picture.ChildrenOf(s) : [])).ToList();
            if (QuotaRules.Check(links, bytes) is { } refusal) return Result.Conflict(QuotaMessages.Full(refusal));
        }
        await quotas.EnsureCountersAsync(joining, ct);
        foreach (var scope in joining) await quotas.AddAsync(scope, bytes, 0, versions, ct);
        foreach (var scope in leaving) await quotas.AddAsync(scope, -bytes, 0, -versions, ct);
        await AnnounceAsync(await PictureAsync(ct), b, ct);
        return Result.Success();
    }

    // ---- reading ----

    /// <summary>The bars for a write charged at <paramref name="point"/>: the person, the unit and the units above it, the tenant.</summary>
    public async Task<IReadOnlyList<QuotaBar>> BarsAsync(ChargePoint point, CancellationToken ct)
    {
        var picture = await PictureAsync(ct);
        var chain = await ChainAsync(point, picture, ct);
        var bars = new List<QuotaBar>();
        var userLimit = picture.UserLimitOf(chain.UserScope, chain);
        // Without a name of their own the caller's bar has none: the client says "You" in the reader's language.
        bars.Add(Bar(picture.Figures(chain.UserScope, userLimit, ""), QuotaKind.User, userLimit, picture));
        foreach (var scope in chain.UnitScopes)
            bars.Add(Bar(picture.Figures(scope), scope == QuotaScopes.Tenant ? QuotaKind.Tenant : QuotaKind.Unit, picture.Figures(scope).Limit, picture));
        return bars;
    }

    internal static QuotaBar Bar(QuotaFigures f, QuotaKind kind, long? limit, Picture picture) =>
        new(f.Scope, f.Name, kind, f.Used, f.Pending, limit, limit is { } l ? Math.Max(0, l - f.Used - f.Pending) : null,
            QuotaRules.Level(f.Load, limit, picture.Node(f.Scope)?.WarnLevels ?? QuotaNode.ParseWarnAt(QuotaNode.DefaultWarnAt)));

    // ---- events ----

    /// <summary>Announces the levels of a write's chain (after a limit was changed: a limit set below the use is an alert at once).</summary>
    public async Task AnnounceAsync(ChargePoint point, CancellationToken ct)
    {
        var picture = await PictureAsync(ct);
        await AnnounceAsync(picture, await ChainAsync(point, picture, ct), ct);
    }

    /// <summary>Raises an event for each scope that reached a new level since it was last announced (once per level).</summary>
    internal async Task AnnounceAsync(Picture before, Chain chain, CancellationToken ct)
    {
        try
        {
            var picture = await PictureAsync(ct);
            var published = false;
            foreach (var scope in chain.All)
            {
                var userLimit = QuotaScopes.IsUser(scope) ? picture.UserLimitOf(scope, chain) : null;
                var f = picture.Figures(scope, userLimit, "A user");
                if (f.Limit is null) continue;
                var level = QuotaRules.Level(f.Load, f.Limit, picture.Node(scope)?.WarnLevels ?? QuotaNode.ParseWarnAt(QuotaNode.DefaultWarnAt));
                var announced = picture.Counter(scope)?.Announced ?? 0;
                if (level == announced) continue;
                await quotas.SetAnnouncedAsync(scope, level, ct);
                if (level > announced && level > 0 && events is not null)
                {
                    events.Publish(level > 100 ? QuotaIntegration.Exceeded : QuotaIntegration.Warning,
                        new StorageQuotaAlert(tenant.TenantId ?? "", scope, f.Name, level, f.Limit, f.Used, f.Pending, clock.GetUtcNow()), $"quota:{scope}:{level}");
                    published = true;
                }
            }
            if (published) await store.SaveAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // An alert that cannot go out never fails the write that caused it.
            _log.LogWarning(e, "Storage: could not announce a quota level.");
        }
    }

    /// <summary>The bar of one scope against its limit, for the tree page.</summary>
    internal static long? LimitOf(Picture picture, string scope) => picture.Figures(scope).Limit;
}
