using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.Web.Quotas;

/// <summary>A scope's new limits (see <see cref="SetQuotaCommand"/>); <see cref="Mode"/> is Allocated unless said otherwise.</summary>
public sealed record SetQuotaRequest(string Scope, long? Limit, QuotaMode? Mode, bool MayBorrow, long? DefaultUserLimit, string? WarnAt, Guid? ContextUnitId);

/// <summary>Enforcing on (true), off (false) or the host's setting (null).</summary>
public sealed record EnforcingRequest(bool? Enforce);

/// <summary>A folder's unit (null: unbound).</summary>
public sealed record BindUnitRequest(Guid? UnitId, bool Force);

/// <summary>
/// The quota tree. <c>/quotas/status</c> is for everyone who uses Storage (the Explorer's status bar and the Properties tab).
/// The rest is the Quotas page: <c>storage.admin</c>, or <c>storage.quota.manage</c> on units, which the use cases check on the
/// unit (the route only asks that the caller holds it somewhere).
/// </summary>
public static class QuotaEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/quotas/status", async (Guid? folderId, ISender sender, CancellationToken ct) => (await sender.Send(new GetQuotaStatusQuery(folderId), ct)).ToOkResult())
            .WithName("Storage_GetQuotaStatus")
            .WithSummary("The caller's quota bars for a folder: their own, the folder's unit and the units above it, the tenant's.");
        app.MapPut("/items/{id:guid}/unit", async (Guid id, BindUnitRequest r, ISender sender, CancellationToken ct) =>
                (await sender.Send(new BindFolderUnitCommand(id, r.UnitId, r.Force), ct)).ToOkResult())
            .WithName("Storage_BindFolderUnit")
            .WithSummary("Binds a folder to an organization unit (null: unbinds it): the files below are charged to the unit's quota, and what they cost moves to it.");
    }

    public static void MapManage(IEndpointRouteBuilder app)
    {
        app.MapGet("/admin/quotas", async (ISender sender, CancellationToken ct) => (await sender.Send(new GetQuotaTreeQuery(), ct)).ToOkResult())
            .WithName("Storage_GetQuotaTree")
            .WithSummary("The quota tree: tenant, units and users the caller manages, with use, limits, what is given to the children and what is left; the units that have no node yet.");
        app.MapPut("/admin/quotas", async (SetQuotaRequest r, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetQuotaCommand(r.Scope, r.Limit, r.Mode ?? QuotaMode.Allocated, r.MayBorrow, r.DefaultUserLimit, r.WarnAt, r.ContextUnitId), ct)).ToOkResult())
            .WithName("Storage_SetQuota")
            .WithSummary("Sets the limits of a unit or a user (making its node): limit, Allocated or Cap, borrowing, default user limit, warning levels. Allocated limits add up to at most the parent's.");
        app.MapDelete("/admin/quotas", async (string scope, Guid? contextUnitId, ISender sender, CancellationToken ct) =>
                (await sender.Send(new RemoveQuotaCommand(scope, contextUnitId), ct)).ToNoContentResult())
            .WithName("Storage_RemoveQuota")
            .WithSummary("Removes a unit's or user's quota node (its children move up to its parent).");
        app.MapPost("/admin/quotas/reconcile", async (bool? correct, ISender sender, CancellationToken ct) =>
                (await sender.Send(new ReconcileQuotasCommand(correct == true), ct)).ToOkResult())
            .WithName("Storage_ReconcileQuotas")
            .WithSummary("Recounts the usage counters from the files and open uploads. Report only unless correct=true.");
        app.MapPost("/admin/quotas/sync", async (ISender sender, CancellationToken ct) => (await sender.Send(new SyncQuotaUnitsCommand(), ct)).ToOkResult())
            .WithName("Storage_SyncQuotaUnits")
            .WithSummary("Reads the organization's unit tree again: moved units carry their quota node and use, removed units hand theirs back to the parent.");
    }

    public static void MapAdmin(IEndpointRouteBuilder app) =>
        app.MapPut("/admin/quotas/enforcing", async (EnforcingRequest r, ISender sender, CancellationToken ct) => (await sender.Send(new SetEnforcingCommand(r.Enforce), ct)).ToOkResult())
            .WithName("Storage_SetQuotaEnforcing")
            .WithSummary("Turns the refusal of writes past a unit's or user's limit on or off for the tenant (on only after a corrected reconcile run).");
}
