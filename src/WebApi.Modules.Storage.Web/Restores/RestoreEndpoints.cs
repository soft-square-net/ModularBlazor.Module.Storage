using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Restores;

namespace soft.square.net.WebApi.Modules.Storage.Web.Restores;

/// <summary>A restore request for a Deep-tier file: <c>Version</c> empty is the current one; the rest fall back on the settings (<c>Storage:Restore</c>).</summary>
public sealed record RequestRestoreRequest(Guid ItemId, int? Version, RestoreSpeed? Speed, int? Days, string? Reason);

/// <summary>
/// Restores of Deep-tier files. Anybody who may read a file asks for it to be restored (a restore costs money and takes minutes to
/// two days; the request says how fast and for how many days); the requester is told by <c>storage.restore-ready.v1</c>. Reading
/// the list: your own requests, or everybody's with <c>all=true</c> (<c>storage.lifecycle</c> or <c>storage.admin</c>).
/// </summary>
public static class RestoreEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/restores", async (RequestRestoreRequest r, ISender sender, CancellationToken ct) =>
                (await sender.Send(new RequestRestoreCommand(r.ItemId, r.Version, r.Speed, r.Days, r.Reason), ct)).ToOkResult())
            .WithName("Storage_RequestRestore")
            .WithSummary("Asks for a Deep-tier file version to be restored: the provider makes a temporary copy (minutes to two days), available for a number of days; the requester is told when it is ready. The same requester asking again for the same bytes gets the request already there.");

        app.MapGet("/restores", async (bool? all, bool? activeOnly, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetRestoresQuery(all ?? false, activeOnly ?? false), ct)).ToOkResult())
            .WithName("Storage_GetRestores")
            .WithSummary("Restore requests, newest first: the caller's own, or everybody's with all=true (storage.lifecycle or storage.admin). Each has its status, when it is ready, until when it is available, and an estimated cost from the price table.");

        app.MapDelete("/restores/{id:guid}", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new CancelRestoreCommand(id), ct)).ToNoContentResult())
            .WithName("Storage_CancelRestore")
            .WithSummary("Withdraws a restore that is not ready yet (its requester, or storage.lifecycle). A restore the provider has begun runs on.");
    }
}
