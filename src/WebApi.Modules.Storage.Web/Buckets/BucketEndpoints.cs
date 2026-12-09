using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.Web.Buckets;

public sealed record CreateBucketRequest(string Name);

/// <summary>Private, or public-read with <see cref="Confirm"/> set to the bucket's name.</summary>
public sealed record SetBucketAccessRequest(BucketAccess Access, string? Confirm);

public sealed record SetBucketCorsRequest(IReadOnlyList<string> Origins);

/// <summary>A tenant's own placement; empty values fall back on the host's settings, all empty removes it.</summary>
public sealed record SetPlacementRequest(string? Connection, string? Bucket, string? Prefix, long? Quota);

/// <summary>Start moving a tenant's existing files; <paramref name="Source"/> limits it to the files in one location ("" is the module's disk).</summary>
public sealed record StartMoveRequest(string? Source, bool KeepOldCopies);

/// <summary>
/// Bucket administration (<c>/admin/...</c>). Connections, buckets and every tenant's placement: platform admins
/// (<c>platform.modules.manage</c>, never while acting as someone), with or without a tenant. The current tenant's
/// placement, read only: Storage admins of the tenant too (<c>/placement</c>).
/// </summary>
public static class BucketEndpoints
{
    public static void MapPlatform(IEndpointRouteBuilder app)
    {
        app.MapGet("/admin/connections", async (ISender sender, CancellationToken ct) =>
                (await sender.Send(new ListConnectionsQuery(), ct)).ToOkResult())
            .WithName("Storage_ListConnections")
            .WithSummary("The configured blob connections (secrets never shown; access keys masked) and the placements that write to each.");

        app.MapPost("/admin/connections/{connection}/test", async (string connection, ISender sender, CancellationToken ct) =>
                (await sender.Send(new TestConnectionCommand(connection), ct)).ToOkResult())
            .WithName("Storage_TestConnection")
            .WithSummary("Ask the connection's server for its buckets (a folder connection: write a probe file), and say how it went.");

        app.MapGet("/admin/connections/{connection}/buckets", async (string connection, ISender sender, CancellationToken ct) =>
                (await sender.Send(new ListBucketsQuery(connection), ct)).ToOkResult())
            .WithName("Storage_ListBuckets")
            .WithSummary("The connection's buckets (a folder connection: its sub-folders), with the placements that write to each.");

        app.MapPost("/admin/connections/{connection}/buckets", async (string connection, CreateBucketRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new CreateBucketCommand(connection, request.Name), ct)).ToOkResult())
            .WithName("Storage_CreateBucket")
            .WithSummary("Create a bucket (private: no policy) on the connection.");

        app.MapDelete("/admin/connections/{connection}/buckets/{bucket}", async (string connection, string bucket, ISender sender, CancellationToken ct) =>
                (await sender.Send(new DeleteBucketCommand(connection, bucket), ct)).ToNoContentResult())
            .WithName("Storage_DeleteBucket")
            .WithSummary("Delete an empty bucket that no placement writes to.");

        app.MapGet("/admin/connections/{connection}/buckets/{bucket}/access", async (string connection, string bucket, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetBucketAccessQuery(connection, bucket), ct)).ToOkResult())
            .WithName("Storage_GetBucketAccess")
            .WithSummary("The bucket's policy (private, public-read or custom) and CORS origins.");

        app.MapPut("/admin/connections/{connection}/buckets/{bucket}/access", async (string connection, string bucket, SetBucketAccessRequest request,
                ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetBucketAccessCommand(connection, bucket, request.Access, request.Confirm), ct)).ToOkResult())
            .WithName("Storage_SetBucketAccess")
            .WithSummary("Make the bucket private (remove its policy) or public-read (confirm with its name). Storage's public folders never need public-read.");

        app.MapPut("/admin/connections/{connection}/buckets/{bucket}/cors", async (string connection, string bucket, SetBucketCorsRequest request,
                ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetBucketCorsCommand(connection, bucket, request.Origins), ct)).ToOkResult())
            .WithName("Storage_SetBucketCors")
            .WithSummary("Let browsers on these origins GET/HEAD the bucket's objects (presigned links fetched by the client); none removes the rules.");

        app.MapGet("/admin/tenants", async (ITenantDirectory tenants, HttpContext http, CancellationToken ct) =>
            {
                var list = new List<PlacementDto>();
                foreach (var tenant in tenants.All.Where(t => t.IsActive).OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase))
                {
                    await using var scope = http.RequestServices.CreateTenantScope(tenant);
                    var placement = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new GetPlacementQuery(), ct);
                    if (placement.IsSuccess) list.Add(placement.Value);
                }
                return TypedResults.Ok<IReadOnlyList<PlacementDto>>(list);
            })
            .WithName("Storage_ListTenantPlacements")
            .WithSummary("Where each active tenant's new files go, its quota and use.");

        app.MapGet("/admin/tenants/{tenant}/placement", (string tenant, HttpContext http, CancellationToken ct) =>
                InTenantAsync<Ok<PlacementDto>>(http, tenant, async sender => (await sender.Send(new GetPlacementQuery(), ct)).ToOkResult()))
            .WithName("Storage_GetTenantPlacement")
            .WithSummary("Where a tenant's new files go, its quota and use.");

        app.MapPut("/admin/tenants/{tenant}/placement", (string tenant, SetPlacementRequest request, HttpContext http, CancellationToken ct) =>
                InTenantAsync<Ok<PlacementDto>>(http, tenant, async sender =>
                    (await sender.Send(new SetPlacementCommand(request.Connection, request.Bucket, request.Prefix, request.Quota), ct)).ToOkResult()))
            .WithName("Storage_SetTenantPlacement")
            .WithSummary("Set where a tenant's new files go (connection, bucket, prefix) and its quota; files already written stay where they are.");

        app.MapGet("/admin/tenants/{tenant}/move", (string tenant, HttpContext http, CancellationToken ct) =>
                InTenantAsync<Ok<MoveDto>>(http, tenant, async sender => (await sender.Send(new GetMoveQuery(), ct)).ToOkResult()))
            .WithName("Storage_GetTenantMove")
            .WithSummary("What moving a tenant's existing files to its placement would do (files elsewhere, by where they are), and the current or last move.");

        app.MapPost("/admin/tenants/{tenant}/move", (string tenant, StartMoveRequest request, HttpContext http, CancellationToken ct) =>
                InTenantAsync<Ok<MoveDto>>(http, tenant, async sender =>
                    (await sender.Send(new StartMoveCommand(request.Source, request.KeepOldCopies), ct)).ToOkResult()))
            .WithName("Storage_StartTenantMove")
            .WithSummary("Start moving a tenant's existing files to where its placement says, in the background; the old copies keep serving until each new copy is verified. One move at a time (409).");

        app.MapPost("/admin/tenants/{tenant}/move/pause", (string tenant, HttpContext http, CancellationToken ct) =>
                InTenantAsync<Ok<MoveDto>>(http, tenant, async sender => (await sender.Send(new ControlMoveCommand(MoveControl.Pause), ct)).ToOkResult()))
            .WithName("Storage_PauseTenantMove")
            .WithSummary("Pause the running move; what is copied stays copied.");

        app.MapPost("/admin/tenants/{tenant}/move/resume", (string tenant, HttpContext http, CancellationToken ct) =>
                InTenantAsync<Ok<MoveDto>>(http, tenant, async sender => (await sender.Send(new ControlMoveCommand(MoveControl.Resume), ct)).ToOkResult()))
            .WithName("Storage_ResumeTenantMove")
            .WithSummary("Carry on with a paused or failed move.");

        app.MapPost("/admin/tenants/{tenant}/move/cancel", (string tenant, HttpContext http, CancellationToken ct) =>
                InTenantAsync<Ok<MoveDto>>(http, tenant, async sender => (await sender.Send(new ControlMoveCommand(MoveControl.Cancel), ct)).ToOkResult()))
            .WithName("Storage_CancelTenantMove")
            .WithSummary("Stop the move for good; files not yet copied stay where they are (start a new move to finish them).");
    }

    public static void MapTenant(IEndpointRouteBuilder app)
    {
        app.MapGet("/placement", async (ISender sender, CancellationToken ct) => (await sender.Send(new GetPlacementQuery(), ct)).ToOkResult())
            .WithName("Storage_GetPlacement")
            .WithSummary("Where the tenant's new files go, its quota and use (Storage admins; set by platform admins).");
    }

    /// <summary>Runs in a scope of another tenant (a platform admin's request may name any active tenant, whatever its own tenant).</summary>
    internal static async Task<Results<T, ProblemHttpResult>> InTenantAsync<T>(HttpContext http, string tenantId,
        Func<ISender, Task<Results<T, ProblemHttpResult>>> run) where T : IResult
    {
        var info = http.RequestServices.GetRequiredService<ITenantDirectory>().Find(tenantId);
        if (info is not { IsActive: true }) return TypedResults.Problem($"There is no active tenant '{tenantId}'.", statusCode: StatusCodes.Status404NotFound);
        await using var scope = http.RequestServices.CreateTenantScope(info);
        return await run(scope.ServiceProvider.GetRequiredService<ISender>());
    }
}
