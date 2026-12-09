using soft.square.net.WebApi.Modules.Storage.Core.AccessControl;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

public sealed record QuotaUnitDto(Guid Id, Guid? ParentId, string Path, string Name);

/// <summary>One scope of the tree page: limits, use, what is given to the children and what is left (the pool).</summary>
public sealed record QuotaNodeDto(string Scope, QuotaKind Kind, string Name, Guid? UnitId, string? UnitPath, string? ParentScope, long? Limit, QuotaMode Mode,
    bool MayBorrow, long? DefaultUserLimit, string WarnAt, bool OverAllocated, long Used, long Pending, long Files, long Allocated, long? Pool, int Level,
    bool CanManage, bool Exists);

public sealed record QuotaTreeDto(IReadOnlyList<QuotaNodeDto> Nodes, IReadOnlyList<QuotaUnitDto> FreeUnits, bool Enforcing, bool CanEnforce, long? TenantLimit,
    QuotaRunDto? LastRun, QuotaRunDto? LastCorrected, bool IsAdmin, bool HasOrganization);

/// <summary>The status bar and the Properties tab: the person's bar, the folder's unit and the units above it, and the tenant's.</summary>
public sealed record QuotaStatus(IReadOnlyList<QuotaBar> Bars, Guid? UnitId, bool Enforcing, bool CanManage);

/// <summary>Who may manage a quota: Storage admins, and holders of <c>storage.quota.manage</c> on the unit or one above it (or tenant-wide).</summary>
public sealed class QuotaAccess(IAccessScopes access, StorageCaller caller, QuotaLedger ledger)
{
    /// <summary>Whether the caller manages the unit at <paramref name="unitPath"/> (null: the tenant itself, which needs a tenant-wide right).</summary>
    public async Task<bool> ManagesAsync(string? unitPath, CancellationToken ct)
    {
        if (await caller.IsAdminAsync(ct)) return true;
        string[] scopes = [AccessScope.Tenant, .. (unitPath is null ? [] : QuotaLedger.PathIds(unitPath).Select(QuotaScopes.Unit))];
        return await access.HasPermissionAsync(StoragePermissions.QuotaManage, scopes, ct);
    }

    /// <summary>The path of a unit from the org tree (null: unknown, or no tree).</summary>
    public async Task<UnitInfo?> UnitAsync(Guid unitId, CancellationToken ct) => (await ledger.TreeAsync(ct)).FirstOrDefault(u => u.Id == unitId);
}

/// <summary>Where a unit's node hangs: the nearest unit above it that has a node, else the tenant.</summary>
public static class QuotaLinks
{
    public static string ParentScopeOf(UnitInfo unit, IReadOnlySet<string> nodeScopes)
    {
        foreach (var ancestor in QuotaLedger.PathIds(unit.Path).Reverse().Skip(1))
            if (nodeScopes.Contains(QuotaScopes.Unit(ancestor))) return QuotaScopes.Unit(ancestor);
        return QuotaScopes.Tenant;
    }
}

// ---- reading ----

/// <summary>The quota bars for what the caller is looking at (<see cref="FolderId"/>: the folder's unit; none: the tenant's root).</summary>
public sealed record GetQuotaStatusQuery(Guid? FolderId) : IQuery<Result<QuotaStatus>>;

public sealed class GetQuotaStatusHandler(IStorageStore store, ItemAccess access, StorageCaller caller, QuotaUnits units, QuotaLedger ledger, QuotaAccess quotaAccess)
    : IQueryHandler<GetQuotaStatusQuery, Result<QuotaStatus>>
{
    public async ValueTask<Result<QuotaStatus>> Handle(GetQuotaStatusQuery query, CancellationToken ct)
    {
        Guid? unit = null;
        if (query.FolderId is { } id)
        {
            var reached = await access.ReachAsync(id, StorageRights.None, ct);
            if (!reached.IsSuccess) return reached.As<QuotaStatus>();
            unit = await units.UnitOfAsync(reached.Value.Chain, ct);
        }
        else if (await store.TopFolderAsync(FolderRole.Homes, ct) is { } homes && await store.HomeAsync(homes.Id, caller.UserId, ct) is { } home)
            unit = await units.UnitOfAsync([homes, home], ct);
        var bars = await ledger.BarsAsync(new ChargePoint(unit, caller.UserId), ct);
        var picture = await ledger.PictureAsync(ct);
        var manages = unit is { } u && await quotaAccess.UnitAsync(u, ct) is { } info ? await quotaAccess.ManagesAsync(info.Path, ct) : await quotaAccess.ManagesAsync(null, ct);
        return new QuotaStatus(bars, unit, picture.Enforcing, manages);
    }
}

/// <summary>The quota tree for the Quotas page: every node the caller manages (everything for a Storage admin), and the units that have none yet.</summary>
public sealed record GetQuotaTreeQuery : IQuery<Result<QuotaTreeDto>>;

public sealed class GetQuotaTreeHandler(IQuotaStore quotas, QuotaLedger ledger, QuotaAccess quotaAccess, StorageCaller caller, IUnitTree tree)
    : IQueryHandler<GetQuotaTreeQuery, Result<QuotaTreeDto>>
{
    public async ValueTask<Result<QuotaTreeDto>> Handle(GetQuotaTreeQuery query, CancellationToken ct)
    {
        var isAdmin = await caller.IsAdminAsync(ct);
        var wholeTenant = await quotaAccess.ManagesAsync(null, ct);
        var picture = await ledger.PictureAsync(ct);
        var units = await ledger.TreeAsync(ct);
        var paths = units.ToDictionary(u => u.Id, u => u.Path);

        var rows = new List<QuotaNodeDto>();
        var scopes = picture.Nodes.Values.Select(n => n.Scope).Append(QuotaScopes.Tenant).Distinct().ToList();
        foreach (var scope in scopes)
        {
            var node = picture.Node(scope);
            var f = picture.Figures(scope);
            var path = node?.UnitPath ?? (QuotaScopes.UnitIdOf(scope) is { } id && paths.TryGetValue(id, out var p) ? p : null);
            var canManage = scope == QuotaScopes.Tenant || QuotaScopes.IsUser(scope) ? wholeTenant : await quotaAccess.ManagesAsync(path, ct);
            if (!canManage && !(scope == QuotaScopes.Tenant)) continue;
            var children = f.Mode == QuotaMode.Allocated ? picture.ChildrenOf(scope) : [];
            var allocated = picture.ChildrenOf(scope).Sum(c => c.Limit ?? 0);
            var counter = picture.Counter(scope);
            rows.Add(new QuotaNodeDto(scope, node?.Kind ?? QuotaKind.Tenant, f.Name, QuotaScopes.UnitIdOf(scope), path, node?.ParentScope, f.Limit, f.Mode, f.MayBorrow,
                node?.DefaultUserLimit, node?.WarnAt ?? QuotaNode.DefaultWarnAt, node?.OverAllocated ?? false, f.Used, f.Pending, counter?.Files ?? 0, allocated,
                f.Limit is { } limit && f.Mode == QuotaMode.Allocated ? Math.Max(0, limit - allocated) : null,
                QuotaRules.Level(f.Load, f.Limit, node?.WarnLevels ?? QuotaNode.ParseWarnAt(QuotaNode.DefaultWarnAt)), canManage, node is not null));
        }
        if (!isAdmin && rows.Count(r => r.CanManage) == 0) return Result<QuotaTreeDto>.Forbidden(StorageMessages.Denied);

        var free = new List<QuotaUnitDto>();
        foreach (var unit in units.Where(u => picture.Node(QuotaScopes.Unit(u.Id)) is null))
            if (await quotaAccess.ManagesAsync(unit.Path, ct)) free.Add(new QuotaUnitDto(unit.Id, unit.ParentId, unit.Path, unit.Name));

        var last = await quotas.LatestRunAsync(false, ct);
        var corrected = await quotas.LatestRunAsync(true, ct);
        return new QuotaTreeDto(rows, free, picture.Enforcing, corrected is not null, picture.TenantLimit,
            last is null ? null : QuotaRunDto.From(last), corrected is null ? null : QuotaRunDto.From(corrected), isAdmin, units.Count > 0);
    }
}

// ---- changing ----

/// <summary>
/// Sets the limits of a scope (<c>tenant</c>, <c>unit:{id}</c> or <c>user:{sub}</c>), making its node if it has none. A unit's limit
/// and borrowing are set by the manager of the unit above it (a tenant-wide manager or Storage admin for a top unit); its mode,
/// default user limit and warning levels by the manager of the unit itself. A user's limit by a manager of <see cref="ContextUnitId"/>.
/// In Allocated mode the limits of the children add up to at most the parent's limit. A limit below the use is allowed: the scope
/// is over quota, nothing is deleted.
/// </summary>
public sealed record SetQuotaCommand(string Scope, long? Limit, QuotaMode Mode, bool MayBorrow, long? DefaultUserLimit, string? WarnAt, Guid? ContextUnitId)
    : ICommand<Result<QuotaNodeDto>>;

public sealed class SetQuotaHandler(IQuotaStore quotas, IStorageStore store, QuotaLedger ledger, QuotaAccess quotaAccess, StorageCaller caller, QuotaReconciler reconciler)
    : ICommandHandler<SetQuotaCommand, Result<QuotaNodeDto>>
{
    public async ValueTask<Result<QuotaNodeDto>> Handle(SetQuotaCommand c, CancellationToken ct)
    {
        var scope = c.Scope.Trim();
        var now = caller.Now;
        var picture = await ledger.PictureAsync(ct);
        var node = await quotas.NodeAsync(scope, ct);
        UnitInfo? unit = null;
        string? parentPath = null;
        var parentScope = QuotaScopes.Tenant;

        if (scope == QuotaScopes.Tenant) return Result<QuotaNodeDto>.Invalid(new ValidationError("The tenant's limit is its placement quota (Storage admin: Placement). Set the units' limits instead."));
        if (QuotaScopes.UnitIdOf(scope) is { } unitId)
        {
            unit = await quotaAccess.UnitAsync(unitId, ct);
            if (unit is null) return Result<QuotaNodeDto>.NotFound("The unit is not in the organization's tree.");
            var known = picture.Nodes.Keys.Where(k => k != scope).ToHashSet();
            parentScope = QuotaLinks.ParentScopeOf(unit, known);
            parentPath = parentScope == QuotaScopes.Tenant ? null : picture.Node(parentScope)?.UnitPath;
            var changesShare = node is null ? c.Limit is not null || c.MayBorrow : node.Limit != c.Limit || node.MayBorrow != c.MayBorrow;
            // The share is the parent's to give; the rest (mode, default user limit, warnings) is the unit's own business.
            if (!await quotaAccess.ManagesAsync(changesShare ? parentPath : unit.Path, ct)) return Result<QuotaNodeDto>.Forbidden(StorageMessages.Denied);
        }
        else if (QuotaScopes.IsUser(scope))
        {
            if (c.Mode != QuotaMode.Allocated || c.MayBorrow || c.DefaultUserLimit is not null)
                return Result<QuotaNodeDto>.Invalid(new ValidationError("A user's quota is one limit."));
            var context = c.ContextUnitId is { } cu ? await quotaAccess.UnitAsync(cu, ct) : null;
            if (!await quotaAccess.ManagesAsync(context?.Path, ct)) return Result<QuotaNodeDto>.Forbidden(StorageMessages.Denied);
        }
        else return Result<QuotaNodeDto>.Invalid(new ValidationError("A scope is 'unit:{id}' or 'user:{id}'."));

        try
        {
            var created = node is null;
            if (node is null)
            {
                var kind = unit is not null ? QuotaKind.Unit : QuotaKind.User;
                var name = unit?.Name ?? (await store.PersonAsync(scope[5..], ct))?.Name ?? scope[5..];
                node = QuotaNode.Create(kind, scope, name, unit?.Path, parentScope, caller.UserId, now);
                quotas.Add(node);
            }
            // The rules, against the figures before the change.
            var self = picture.Figures(scope);
            if (unit is not null)
            {
                if (picture.Figures(parentScope) is var parent && QuotaRules.CheckAllocation(parent, scope, c.Limit, picture.ChildrenOf(parentScope)) is { } over)
                    return Result<QuotaNodeDto>.Conflict(over.Message);
                if (QuotaRules.CheckDivision(self, c.Limit, c.Mode, picture.ChildrenOf(scope)) is { } given) return Result<QuotaNodeDto>.Conflict(given.Message);
            }
            node.SetLimits(c.Limit, c.Mode, c.MayBorrow, c.DefaultUserLimit, c.WarnAt, caller.UserId, now);
            node.FlagOverAllocated(false);
            if (node.Kind == QuotaKind.User && node.IsEmpty) quotas.Remove(node);
            await quotas.SaveAsync(ct);
            await quotas.EnsureCountersAsync([scope], ct);
            if (created && node.Kind == QuotaKind.Unit)
            {
                await RelinkAsync(quotas, ledger, ct);
                // The new node starts at zero: what its unit already holds is counted by a corrected run (once counters were ever corrected).
                if (await quotas.LatestRunAsync(true, ct) is not null) await reconciler.RunAsync(true, caller.UserId, ct);
            }
            await ledger.AnnounceAsync(new ChargePoint(QuotaScopes.UnitIdOf(scope), caller.UserId), ct);
        }
        catch (DomainException e) { return Result<QuotaNodeDto>.Invalid(new ValidationError(e.Message)); }

        var after = await ledger.PictureAsync(ct);
        var f = after.Figures(scope);
        var allocated = after.ChildrenOf(scope).Sum(x => x.Limit ?? 0);
        var n = after.Node(scope);
        return new QuotaNodeDto(scope, n?.Kind ?? QuotaKind.User, f.Name, QuotaScopes.UnitIdOf(scope), n?.UnitPath, n?.ParentScope, f.Limit, f.Mode, f.MayBorrow, n?.DefaultUserLimit,
            n?.WarnAt ?? QuotaNode.DefaultWarnAt, n?.OverAllocated ?? false, f.Used, f.Pending, after.Counter(scope)?.Files ?? 0, allocated,
            f.Limit is { } l && f.Mode == QuotaMode.Allocated ? Math.Max(0, l - allocated) : null,
            QuotaRules.Level(f.Load, f.Limit, n?.WarnLevels ?? QuotaNode.ParseWarnAt(QuotaNode.DefaultWarnAt)), true, n is not null);
    }

    /// <summary>Every unit node hangs from the nearest unit above it that has a node (a node added or removed in the middle moves the ones below).</summary>
    internal static async Task RelinkAsync(IQuotaStore quotas, QuotaLedger ledger, CancellationToken ct)
    {
        var tree = (await ledger.TreeAsync(ct)).ToDictionary(u => u.Id);
        var nodes = await quotas.TrackedNodesAsync(ct);
        var scopes = nodes.Select(n => n.Scope).ToHashSet();
        foreach (var node in nodes.Where(n => n.Kind == QuotaKind.Unit))
        {
            if (QuotaScopes.UnitIdOf(node.Scope) is not { } id || !tree.TryGetValue(id, out var unit)) continue;
            var parent = QuotaLinks.ParentScopeOf(unit, scopes);
            if (parent != node.ParentScope) node.Relocate(node.Name, node.UnitPath, parent, DateTimeOffset.UtcNow);
        }
        await quotas.SaveAsync(ct);
    }
}

/// <summary>Takes a unit's or user's node away (its children move up to its parent; its folders keep their unit). Counters are corrected by the next run.</summary>
public sealed record RemoveQuotaCommand(string Scope, Guid? ContextUnitId) : ICommand<Result>;

public sealed class RemoveQuotaHandler(IQuotaStore quotas, QuotaLedger ledger, QuotaAccess quotaAccess) : ICommandHandler<RemoveQuotaCommand, Result>
{
    public async ValueTask<Result> Handle(RemoveQuotaCommand c, CancellationToken ct)
    {
        var node = await quotas.NodeAsync(c.Scope.Trim(), ct);
        if (node is null || node.Kind == QuotaKind.Tenant) return Result.NotFound("There is no such quota.");
        var parentPath = node.Kind == QuotaKind.Unit && node.ParentScope is { } ps && ps != QuotaScopes.Tenant ? (await quotas.NodeAsync(ps, ct))?.UnitPath : null;
        var path = node.Kind == QuotaKind.User ? (c.ContextUnitId is { } cu ? (await quotaAccess.UnitAsync(cu, ct))?.Path : null) : parentPath;
        if (!await quotaAccess.ManagesAsync(path, ct)) return Result.Forbidden(StorageMessages.Denied);
        quotas.Remove(node);
        await quotas.SaveAsync(ct);
        if (node.Kind == QuotaKind.Unit) await SetQuotaHandler.RelinkAsync(quotas, ledger, ct);
        return Result.Success();
    }
}

/// <summary>Turns enforcing on or off for the tenant (null: the host's setting). Needs a corrected reconcile run first, so every file is counted.</summary>
public sealed record SetEnforcingCommand(bool? Enforce) : ICommand<Result<QuotaTreeDto>>;

public sealed class SetEnforcingHandler(IQuotaStore quotas, StorageCaller caller, ISender sender) : ICommandHandler<SetEnforcingCommand, Result<QuotaTreeDto>>
{
    public async ValueTask<Result<QuotaTreeDto>> Handle(SetEnforcingCommand c, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct)) return Result<QuotaTreeDto>.Forbidden(StorageMessages.Denied);
        if (c.Enforce == true && await quotas.LatestRunAsync(true, ct) is null)
            return Result<QuotaTreeDto>.Conflict("Count the existing files first: run the reconcile job with Correct, then enforce.");
        var node = await quotas.NodeAsync(QuotaScopes.Tenant, ct);
        if (node is null)
        {
            node = QuotaNode.Create(QuotaKind.Tenant, QuotaScopes.Tenant, "The tenant", null, null, caller.UserId, caller.Now);
            quotas.Add(node);
        }
        node.SetEnforce(c.Enforce, caller.UserId, caller.Now);
        await quotas.SaveAsync(ct);
        return await sender.Send(new GetQuotaTreeQuery(), ct);
    }
}

/// <summary>Recounts the counters from the files. <see cref="Correct"/> false: report only (nothing changes).</summary>
public sealed record ReconcileQuotasCommand(bool Correct) : ICommand<Result<QuotaRunDto>>;

public sealed class ReconcileQuotasHandler(QuotaReconciler reconciler, QuotaAccess quotaAccess, StorageCaller caller) : ICommandHandler<ReconcileQuotasCommand, Result<QuotaRunDto>>
{
    public async ValueTask<Result<QuotaRunDto>> Handle(ReconcileQuotasCommand c, CancellationToken ct)
    {
        if (!await quotaAccess.ManagesAsync(null, ct)) return Result<QuotaRunDto>.Forbidden(StorageMessages.Denied);
        return QuotaRunDto.From(await reconciler.RunAsync(c.Correct, caller.UserId, ct));
    }
}

/// <summary>
/// Binds a folder to a unit (null: unbinds it): the files below it that have no unit of their own are charged to the unit from
/// now on, and what they already cost moves from the old unit to the new one (refused when the new one has no room, unless
/// <see cref="Force"/> by a Storage admin). Needs Change permissions on the folder and the right to manage the unit.
/// </summary>
public sealed record BindFolderUnitCommand(Guid FolderId, Guid? UnitId, bool Force) : ICommand<Result<ItemDto>>;

public sealed class BindFolderUnitHandler(IStorageStore store, ItemAccess access, StorageCaller caller, QuotaUnits units, QuotaLedger ledger, QuotaAccess quotaAccess)
    : ICommandHandler<BindFolderUnitCommand, Result<ItemDto>>
{
    public async ValueTask<Result<ItemDto>> Handle(BindFolderUnitCommand c, CancellationToken ct)
    {
        var reached = await access.ReachAsync(c.FolderId, StorageRights.ChangePermissions, ct);
        if (!reached.IsSuccess) return reached.As<ItemDto>();
        var folder = reached.Value.Item;
        if (!folder.IsFolder) return Result<ItemDto>.Invalid(new ValidationError("Only a folder is bound to a unit."));
        var force = c.Force && await caller.IsAdminAsync(ct);

        UnitInfo? target = null;
        if (c.UnitId is { } id)
        {
            target = await quotaAccess.UnitAsync(id, ct);
            if (target is null) return Result<ItemDto>.NotFound("The unit is not in the organization's tree.");
            if (!await quotaAccess.ManagesAsync(target.Path, ct)) return Result<ItemDto>.Forbidden(StorageMessages.Denied);
        }
        else if (folder.UnitId is { } current && await quotaAccess.UnitAsync(current, ct) is { } was && !await quotaAccess.ManagesAsync(was.Path, ct))
            return Result<ItemDto>.Forbidden(StorageMessages.Denied);

        var before = await units.UnitOfAsync(reached.Value.Chain, ct);
        var after = c.UnitId ?? await units.UnitOfAsync([.. reached.Value.Chain.Take(reached.Value.Chain.Count - 1)], ct);
        var below = await store.SubtreeAsync(folder, ct);
        var (bytes, versions) = QuotaUnits.InheritingBytes([folder, .. below]);

        var moved = await ledger.TransferAsync(before, after, bytes, versions, force, ct);
        if (!moved.IsSuccess) return moved.As<ItemDto>();
        try { folder.BindUnit(c.UnitId, caller.UserId, caller.Now); }
        catch (DomainException e)
        {
            await ledger.TransferAsync(after, before, bytes, versions, force: true, ct);
            return Result<ItemDto>.Invalid(new ValidationError(e.Message));
        }
        await store.SaveAsync(ct);
        return ItemDto.From(folder, reached.Value.Rights);
    }
}

/// <summary>
/// Reads the org tree again: units that moved (new parent, new path) carry their node and their use along (the old
/// parents give it up, the new ones take it); a unit that is gone hands its allocation back to its parent's pool and its
/// folders to the unit above. A parent whose children no longer fit in it marks them over-allocated; nothing is blocked.
/// </summary>
public sealed record SyncQuotaUnitsCommand : ICommand<Result<int>>;

public sealed class SyncQuotaUnitsHandler(IQuotaStore quotas, QuotaLedger ledger, StorageCaller caller, QuotaAccess quotaAccess, TimeProvider clock)
    : ICommandHandler<SyncQuotaUnitsCommand, Result<int>>
{
    public async ValueTask<Result<int>> Handle(SyncQuotaUnitsCommand command, CancellationToken ct)
    {
        if (!await quotaAccess.ManagesAsync(null, ct)) return Result<int>.Forbidden(StorageMessages.Denied);
        return await ApplyAsync(ct);
    }

    /// <summary>The sync itself (the sweeper runs it without a caller). Returns how many nodes changed.</summary>
    public async Task<Result<int>> ApplyAsync(CancellationToken ct)
    {
        var units = (await ledger.TreeAsync(ct)).ToDictionary(u => u.Id);
        if (units.Count == 0) return 0;
        var now = clock.GetUtcNow();
        var nodes = (await quotas.TrackedNodesAsync(ct)).ToList();
        var picture = await ledger.PictureAsync(ct);
        var changed = 0;

        // Units that are gone: their children move up, their folders are re-bound, the node goes.
        foreach (var gone in nodes.Where(n => n.Kind == QuotaKind.Unit && (QuotaScopes.UnitIdOf(n.Scope) is not { } id || !units.ContainsKey(id))).ToList())
        {
            var up = gone.UnitPath is { } p ? QuotaLedger.PathIds(p).Reverse().Skip(1).FirstOrDefault(a => units.ContainsKey(a)) : Guid.Empty;
            foreach (var folder in await quotas.FoldersBoundToAsync(QuotaScopes.UnitIdOf(gone.Scope)!.Value, ct))
                folder.BindUnit(up == Guid.Empty ? null : up, "system", now);
            quotas.Remove(gone);
            nodes.Remove(gone);
            changed++;
        }

        var scopes = nodes.Select(n => n.Scope).ToHashSet();
        var oldChains = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var node in nodes.Where(n => n.Kind == QuotaKind.Unit))
        {
            if (QuotaScopes.UnitIdOf(node.Scope) is not { } id || !units.TryGetValue(id, out var unit)) continue;
            var parent = QuotaLinks.ParentScopeOf(unit, scopes);
            if (parent == node.ParentScope && node.UnitPath == unit.Path && node.Name == unit.Name) continue;
            if (parent != node.ParentScope)
            {
                // Its use leaves the old ancestors and joins the new ones.
                var counter = picture.Counter(node.Scope);
                if (counter is { } c && (c.Used != 0 || c.Files != 0))
                {
                    var oldUp = Up(node.ParentScope, picture);
                    var newUp = Up(parent, picture, nodes);
                    await quotas.EnsureCountersAsync(newUp, ct);
                    foreach (var s in oldUp.Except(newUp)) await quotas.AddAsync(s, -c.Used, 0, -c.Files, ct);
                    foreach (var s in newUp.Except(oldUp)) await quotas.AddAsync(s, c.Used, 0, c.Files, ct);
                }
            }
            node.Relocate(unit.Name, unit.Path, parent, now);
            changed++;
        }

        // A parent that cannot hold what it gave out any more: its children are marked, not changed.
        foreach (var group in nodes.Where(n => n.Kind == QuotaKind.Unit).GroupBy(n => n.ParentScope ?? QuotaScopes.Tenant))
        {
            var limit = group.Key == QuotaScopes.Tenant ? picture.TenantLimit : nodes.FirstOrDefault(n => n.Scope == group.Key)?.Limit;
            var mode = nodes.FirstOrDefault(n => n.Scope == group.Key)?.Mode ?? QuotaMode.Allocated;
            var over = mode == QuotaMode.Allocated && limit is { } l && group.Sum(n => n.Limit ?? 0) > l;
            foreach (var node in group.Where(n => n.OverAllocated != over)) { node.FlagOverAllocated(over); changed++; }
        }
        await quotas.SaveAsync(ct);
        return changed;
    }

    /// <summary>The scope and every scope above it, from the picture's nodes.</summary>
    private static List<string> Up(string? scope, QuotaLedger.Picture picture, IEnumerable<QuotaNode>? nodes = null)
    {
        var byScope = (nodes ?? picture.Nodes.Values).ToDictionary(n => n.Scope);
        var result = new List<string>();
        while (scope is not null && scope != QuotaScopes.Tenant && !result.Contains(scope))
        {
            result.Add(scope);
            scope = byScope.GetValueOrDefault(scope)?.ParentScope;
        }
        result.Add(QuotaScopes.Tenant);
        return result;
    }
}
