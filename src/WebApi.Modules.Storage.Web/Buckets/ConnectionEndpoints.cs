using System.Text;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.Web.Buckets;

// Requests that carry a secret key hide it from ToString (so it never reaches a log); responses have no field for one.

/// <summary>A tenant's own connection. <see cref="SecretKey"/> goes in once (Keys mode) and is never returned.</summary>
public sealed record CreateConnectionRequest(string Name, ConnectionProvider Provider, string? ServiceUrl, string? Region, bool ForcePathStyle,
    string? PublicUrl, string? StorageClass, CredentialMode Mode, string? AccessKey, string? SecretKey, string? RoleArn, string? ExternalId)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Name = {Name}, Provider = {Provider}, Mode = {Mode}, SecretKey = {(SecretKey is null ? "" : SecretRedactor.Mask)}");
        return true;
    }
}

/// <summary>Everything about a connection but its name and keys.</summary>
public sealed record UpdateConnectionRequest(ConnectionProvider Provider, string? ServiceUrl, string? Region, bool ForcePathStyle, string? PublicUrl,
    string? StorageClass, CredentialMode Mode, string? RoleArn, string? ExternalId);

/// <summary>New keys for a connection; tried (with <see cref="Bucket"/>, or the placement's bucket) before they replace the old ones.</summary>
public sealed record RotateKeysRequest(string AccessKey, string SecretKey, string? Bucket)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Bucket = {Bucket}, SecretKey = {SecretRedactor.Mask}");
        return true;
    }
}

/// <summary>A new bucket and what it gets (default: private, SSE-S3, versioning on).</summary>
public sealed record CreateConnectionBucketRequest(string Name, BucketCreateOptions? Options);

/// <summary>Where a tier's new files go; no connection removes the tenant's own setting for the tier.</summary>
public sealed record AttachRequest(StorageTier Tier, string? Connection, string? Bucket, string? Prefix);

/// <summary>
/// A tenant's own connections. Mapped twice: <c>/connections</c> for the tenant's Storage connection managers
/// (<c>storage.connections</c>) and platform admins inside the tenant, and <c>/admin/tenants/{tenant}/connections</c> for
/// platform admins, who name the tenant. Neither returns a secret: the list has <c>hasSecretKey</c> and a masked access key.
/// </summary>
public static class ConnectionEndpoints
{
    public static void MapTenant(IEndpointRouteBuilder app) => Map(app, "/connections", "Own", admin: false);

    public static void MapPlatform(IEndpointRouteBuilder app) => Map(app, "/admin/tenants/{tenant}/connections", "Tenant", admin: true);

    private static void Map(IEndpointRouteBuilder app, string root, string name, bool admin)
    {
        app.MapGet(root, (HttpContext http, CancellationToken ct) =>
                Run<Ok<IReadOnlyList<ConnectionDto>>>(http, admin, async sender => (await sender.Send(new ListConnectionsOfTenantQuery(), ct)).ToOkResult()))
            .WithName($"Storage_List{name}Connections")
            .WithSummary("The connections the tenant can use: its own and the host's. Secrets never shown (hasSecretKey, masked access key).");

        app.MapPost(root, (CreateConnectionRequest r, HttpContext http, CancellationToken ct) =>
                Run<Ok<ConnectionDto>>(http, admin, async sender => (await sender.Send(new CreateConnectionCommand(r.Name, r.Provider, r.ServiceUrl, r.Region,
                    r.ForcePathStyle, r.PublicUrl, r.StorageClass, r.Mode, r.AccessKey, r.SecretKey, r.RoleArn, r.ExternalId), ct)).ToOkResult()))
            .WithName($"Storage_Create{name}Connection")
            .WithSummary("Make a connection of the tenant's own. The secret key is write-only: kept encrypted, never returned.");

        app.MapPut(root + "/{connection}", (string connection, UpdateConnectionRequest r, HttpContext http, CancellationToken ct) =>
                Run<Ok<ConnectionDto>>(http, admin, async sender => (await sender.Send(new UpdateConnectionCommand(connection, r.Provider, r.ServiceUrl, r.Region,
                    r.ForcePathStyle, r.PublicUrl, r.StorageClass, r.Mode, r.RoleArn, r.ExternalId), ct)).ToOkResult()))
            .WithName($"Storage_Update{name}Connection")
            .WithSummary("Change a connection's server, region or sign-in mode (not its keys, see /keys).");

        app.MapPut(root + "/{connection}/keys", (string connection, RotateKeysRequest r, HttpContext http, CancellationToken ct) =>
                Run<Ok<ConnectionDto>>(http, admin, async sender => (await sender.Send(new RotateConnectionKeysCommand(connection, r.AccessKey, r.SecretKey, r.Bucket), ct)).ToOkResult()))
            .WithName($"Storage_Rotate{name}ConnectionKeys")
            .WithSummary("Replace a connection's keys: the new keys are tried first, and swapped in only when they work.");

        app.MapDelete(root + "/{connection}", (string connection, HttpContext http, CancellationToken ct) =>
                Run<NoContent>(http, admin, async sender => (await sender.Send(new DeleteConnectionCommand(connection), ct)).ToNoContentResult()))
            .WithName($"Storage_Delete{name}Connection")
            .WithSummary("Remove a connection of the tenant's own, when no placement or file uses it.");

        app.MapPost(root + "/{connection}/test", (string connection, string? bucket, HttpContext http, CancellationToken ct) =>
                Run<Ok<ConnectionProbeDto>>(http, admin, async sender => (await sender.Send(new ProbeConnectionCommand(connection, bucket), ct)).ToOkResult()))
            .WithName($"Storage_Test{name}Connection")
            .WithSummary("Try the connection: with a bucket, head it and write, read and delete a probe object; without, list the buckets.");

        app.MapGet(root + "/{connection}/buckets", (string connection, HttpContext http, CancellationToken ct) =>
                Run<Ok<IReadOnlyList<BucketDto>>>(http, admin, async sender => (await sender.Send(new ListBucketsQuery(connection), ct)).ToOkResult()))
            .WithName($"Storage_List{name}ConnectionBuckets")
            .WithSummary("The connection's buckets, with the placements that write to each.");

        app.MapPost(root + "/{connection}/buckets", (string connection, CreateConnectionBucketRequest r, HttpContext http, CancellationToken ct) =>
                Run<Ok<BucketCreatedDto>>(http, admin, async sender =>
                    (await sender.Send(new CreateBucketWithOptionsCommand(connection, r.Name, r.Options ?? new BucketCreateOptions()), ct)).ToOkResult()))
            .WithName($"Storage_Create{name}ConnectionBucket")
            .WithSummary("Make a bucket: public access blocked, and encryption, versioning, object lock and tags as asked. Returns what was applied, step by step.");

        app.MapPut(root + "/attach", (AttachRequest r, HttpContext http, CancellationToken ct) =>
                Run<Ok<PlacementDto>>(http, admin, async sender => (await sender.Send(new AttachConnectionCommand(r.Tier, r.Connection, r.Bucket, r.Prefix), ct)).ToOkResult()))
            .WithName($"Storage_Attach{name}Connection")
            .WithSummary("Make a connection's bucket the place where a tier's new files go; files already written stay where they are.");
    }

    private static Task<Results<T, ProblemHttpResult>> Run<T>(HttpContext http, bool admin, Func<ISender, Task<Results<T, ProblemHttpResult>>> run) where T : IResult =>
        admin
            ? BucketEndpoints.InTenantAsync(http, http.GetRouteValue("tenant")?.ToString() ?? "", run)
            : run(http.RequestServices.GetRequiredService<ISender>());
}
