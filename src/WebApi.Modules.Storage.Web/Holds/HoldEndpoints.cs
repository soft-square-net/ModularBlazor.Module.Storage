using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Holds;

namespace soft.square.net.WebApi.Modules.Storage.Web.Holds;

public sealed record PlaceHoldRequest(int? FileVersion, string Owner, string Reference, string? Reason, bool Legal = false);

public sealed record ReleaseHoldsRequest(string Owner, string Reference);

public sealed record SyncHoldsRequest(string Owner, string Reference, IReadOnlyList<WantedHold> Holds, string? Reason = null);

public sealed record SetTierRequest(IReadOnlyList<Guid> ItemIds, StorageTier Tier, bool CurrentVersionOnly = false);

/// <summary>
/// The files' lifecycle: holds (other modules keep the files they use from going away) and tiers (where the bytes are
/// kept). Reading needs Read attributes on the file; changing needs <c>storage.lifecycle</c> or <c>storage.admin</c>.
/// </summary>
public static class HoldEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/items/{id:guid}/holds", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetHoldsQuery(id), ct)).ToOkResult())
            .WithName("Storage_GetHolds")
            .WithSummary("A file's holds: who keeps it (an owner module and its reference), for which version, and why.");

        app.MapPost("/items/{id:guid}/holds", async (Guid id, PlaceHoldRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new PlaceHoldCommand(id, request.FileVersion, request.Owner, request.Reference, request.Reason, request.Legal), ct))
                .ToOkResult())
            .WithName("Storage_PlaceHold")
            .WithSummary("Hold a file (or one version) so it is not deleted, purged or pruned (storage.lifecycle); the same owner, reference and version again answers the hold already there.");

        app.MapDelete("/holds/{id:guid}", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new ReleaseHoldCommand(id), ct)).ToOkResult())
            .WithName("Storage_ReleaseHold")
            .WithSummary("Release a hold (storage.lifecycle; a legal hold needs storage.legal-holds).");

        app.MapPost("/holds/release", async (ReleaseHoldsRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new ReleaseHoldsCommand(request.Owner, request.Reference), ct)).ToOkResult())
            .WithName("Storage_ReleaseHolds")
            .WithSummary("Release every hold an owner placed for a reference, on any file; answers how many (legal holds stay unless you may release them).");

        app.MapGet("/holds", async (string owner, string reference, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetHoldsByReferenceQuery(owner, reference), ct)).ToOkResult())
            .WithName("Storage_GetHoldsByReference")
            .WithSummary("Every hold an owner placed for a reference, on any file (storage.lifecycle): e.g. the file versions a published post pins (owner content, reference post:42).");

        app.MapPut("/holds/sync", async (SyncHoldsRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SyncHoldsCommand(request.Owner, request.Reference, request.Holds, request.Reason), ct)).ToOkResult())
            .WithName("Storage_SyncHolds")
            .WithSummary("Make an owner's holds for a reference exactly these files and versions, in one save (storage.lifecycle): missing ones are placed, others released (never legal holds). Files that cannot be held are reported.");

        app.MapGet("/tiers", async (ISender sender, CancellationToken ct) => (await sender.Send(new GetTiersQuery(), ct)).ToOkResult())
            .WithName("Storage_GetTiers")
            .WithSummary("The storage tiers this tenant can use: Hot, and Cool and Archive when configured.");

        app.MapGet("/items/{id:guid}/tiers", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetFileTiersQuery(id), ct)).ToOkResult())
            .WithName("Storage_GetFileTiers")
            .WithSummary("Where a file's versions are kept (Hot, Cool, Archive), and moves under way.");

        app.MapPost("/items/tier", async (SetTierRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetTierCommand(request.ItemIds, request.Tier, request.CurrentVersionOnly), ct)).ToOkResult())
            .WithName("Storage_SetTier")
            .WithSummary("Move files' bytes to a tier (storage.lifecycle), in the background; the files stay readable.");
    }
}
