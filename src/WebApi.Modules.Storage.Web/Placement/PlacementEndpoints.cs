using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.Web.Placement;

public sealed record CreateCollectionRequest(Guid? ParentId, string Name, FolderPlacementSpec? Placement);

public sealed record SetCollectionQuotaRequest(long? Limit);

/// <summary>Collections (a folder with a place of its own), folder placements and the fixity job.</summary>
public static class PlacementEndpoints
{
    /// <summary>
    /// Collections and their quota: Storage users (the use cases ask for lifecycle or admin) and <c>storage.archive-write</c>, the central archive's intake.
    /// </summary>
    public static void MapCollections(IEndpointRouteBuilder app)
    {
        app.MapPost("/collections", async (CreateCollectionRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new CreateCollectionCommand(request.ParentId, request.Name, request.Placement), ct)).ToOkResult())
            .WithName("Storage_CreateCollection")
            .WithSummary("Make a collection: a folder that may keep its files in a bucket and prefix of its own (storage.lifecycle; choosing the place needs storage.connections).");

        app.MapGet("/collections/{id:guid}/quota", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetCollectionQuotaQuery(id), ct)).ToOkResult())
            .WithName("Storage_GetCollectionQuota")
            .WithSummary("A collection's byte limit and what its folder holds (storage.lifecycle).");

        app.MapPut("/collections/{id:guid}/quota", async (Guid id, SetCollectionQuotaRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetCollectionQuotaCommand(id, request.Limit), ct)).ToOkResult())
            .WithName("Storage_SetCollectionQuota")
            .WithSummary("Set a collection's byte limit: a node in the quota tree under the tenant, bound to the folder so its files are counted (storage.lifecycle).");

        app.MapGet("/collections/by-name", async (string name, ISender sender, CancellationToken ct) =>
                (await sender.Send(new FindCollectionQuery(name), ct)).ToOkResult())
            .WithName("Storage_FindCollection")
            .WithSummary("A collection of the shared files by its name (storage.lifecycle or storage.archive-write): one answer, never a listing.");
    }

    /// <summary>Everyone who may place files: fixity needs lifecycle or admin (the use cases check).</summary>
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/folders/{id:guid}/placement", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetFolderPlacementQuery(id), ct)).ToOkResult())
            .WithName("Storage_GetFolderPlacement")
            .WithSummary("Where a folder's new files go: its own placement, or the nearest one above it.");

        app.MapGet("/fixity", async (int? take, ISender sender, CancellationToken ct) => (await sender.Send(new GetFixityQuery(take ?? 50), ct)).ToOkResult())
            .WithName("Storage_GetFixity")
            .WithSummary("How many blobs are hashed and checked, and the ones whose bytes no longer match their hash (storage.lifecycle).");

        app.MapPost("/fixity/run", async (ISender sender, CancellationToken ct) => (await sender.Send(new RunFixityCommand(), ct)).ToOkResult())
            .WithName("Storage_RunFixity")
            .WithSummary("Run a fixity round now: hash what has no hash, re-verify the oldest checks (storage.lifecycle).");
    }

    /// <summary>Choosing a folder's place: connection managers, and platform admins inside the tenant.</summary>
    public static void MapManage(IEndpointRouteBuilder app)
    {
        app.MapPut("/folders/{id:guid}/placement", async (Guid id, FolderPlacementSpec spec, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetFolderPlacementCommand(id, spec), ct)).ToOkResult())
            .WithName("Storage_SetFolderPlacement")
            .WithSummary("Make a folder keep its new files in a connection's bucket and prefix (files already written stay where they are).");

        app.MapDelete("/folders/{id:guid}/placement", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new RemoveFolderPlacementCommand(id), ct)).ToNoContentResult())
            .WithName("Storage_RemoveFolderPlacement")
            .WithSummary("Take a folder's own placement away, when no file lives under it.");
    }
}
