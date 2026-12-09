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
    public static void MapTenant(IEndpointRouteBuilder app)
    {
        const string root = "/connections";
        app.MapGet(root, (HttpContext h, CancellationToken ct) => List(h, null, ct)).WithName("Storage_ListOwnConnections").WithSummary(ListSummary);
        app.MapPost(root, (CreateConnectionRequest r, HttpContext h, CancellationToken ct) => Create(h, null, r, ct)).WithName("Storage_CreateOwnConnection").WithSummary(CreateSummary);
        app.MapPut(root + "/{connection}", (string connection, UpdateConnectionRequest r, HttpContext h, CancellationToken ct) => Update(h, null, connection, r, ct))
            .WithName("Storage_UpdateOwnConnection").WithSummary(UpdateSummary);
        app.MapPut(root + "/{connection}/keys", (string connection, RotateKeysRequest r, HttpContext h, CancellationToken ct) => Rotate(h, null, connection, r, ct))
            .WithName("Storage_RotateOwnConnectionKeys").WithSummary(RotateSummary);
        app.MapDelete(root + "/{connection}", (string connection, HttpContext h, CancellationToken ct) => Delete(h, null, connection, ct))
            .WithName("Storage_DeleteOwnConnection").WithSummary(DeleteSummary);
        app.MapPost(root + "/{connection}/test", (string connection, string? bucket, HttpContext h, CancellationToken ct) => Test(h, null, connection, bucket, ct))
            .WithName("Storage_TestOwnConnection").WithSummary(TestSummary);
        app.MapGet(root + "/{connection}/buckets", (string connection, HttpContext h, CancellationToken ct) => Buckets(h, null, connection, ct))
            .WithName("Storage_ListOwnConnectionBuckets").WithSummary(BucketsSummary);
        app.MapPost(root + "/{connection}/buckets", (string connection, CreateConnectionBucketRequest r, HttpContext h, CancellationToken ct) => CreateBucket(h, null, connection, r, ct))
            .WithName("Storage_CreateOwnConnectionBucket").WithSummary(CreateBucketSummary);
        app.MapPut(root + "/attach", (AttachRequest r, HttpContext h, CancellationToken ct) => Attach(h, null, r, ct)).WithName("Storage_AttachOwnConnection").WithSummary(AttachSummary);
    }

    public static void MapPlatform(IEndpointRouteBuilder app)
    {
        const string root = "/admin/tenants/{tenant}/connections";
        app.MapGet(root, (string tenant, HttpContext h, CancellationToken ct) => List(h, tenant, ct)).WithName("Storage_ListTenantConnections").WithSummary(ListSummary);
        app.MapPost(root, (string tenant, CreateConnectionRequest r, HttpContext h, CancellationToken ct) => Create(h, tenant, r, ct)).WithName("Storage_CreateTenantConnection").WithSummary(CreateSummary);
        app.MapPut(root + "/{connection}", (string tenant, string connection, UpdateConnectionRequest r, HttpContext h, CancellationToken ct) => Update(h, tenant, connection, r, ct))
            .WithName("Storage_UpdateTenantConnection").WithSummary(UpdateSummary);
        app.MapPut(root + "/{connection}/keys", (string tenant, string connection, RotateKeysRequest r, HttpContext h, CancellationToken ct) => Rotate(h, tenant, connection, r, ct))
            .WithName("Storage_RotateTenantConnectionKeys").WithSummary(RotateSummary);
        app.MapDelete(root + "/{connection}", (string tenant, string connection, HttpContext h, CancellationToken ct) => Delete(h, tenant, connection, ct))
            .WithName("Storage_DeleteTenantConnection").WithSummary(DeleteSummary);
        app.MapPost(root + "/{connection}/test", (string tenant, string connection, string? bucket, HttpContext h, CancellationToken ct) => Test(h, tenant, connection, bucket, ct))
            .WithName("Storage_TestTenantConnection").WithSummary(TestSummary);
        app.MapGet(root + "/{connection}/buckets", (string tenant, string connection, HttpContext h, CancellationToken ct) => Buckets(h, tenant, connection, ct))
            .WithName("Storage_ListTenantConnectionBuckets").WithSummary(BucketsSummary);
        app.MapPost(root + "/{connection}/buckets", (string tenant, string connection, CreateConnectionBucketRequest r, HttpContext h, CancellationToken ct) => CreateBucket(h, tenant, connection, r, ct))
            .WithName("Storage_CreateTenantConnectionBucket").WithSummary(CreateBucketSummary);
        app.MapPut(root + "/attach", (string tenant, AttachRequest r, HttpContext h, CancellationToken ct) => Attach(h, tenant, r, ct)).WithName("Storage_AttachTenantConnection").WithSummary(AttachSummary);
    }

    private const string ListSummary = "The connections the tenant can use: its own and the host's. Secrets never shown (hasSecretKey, masked access key).";
    private const string CreateSummary = "Make a connection of the tenant's own. The secret key is write-only: kept encrypted, never returned.";
    private const string UpdateSummary = "Change a connection's server, region or sign-in mode (not its keys, see /keys).";
    private const string RotateSummary = "Replace a connection's keys: the new keys are tried first, and swapped in only when they work.";
    private const string DeleteSummary = "Remove a connection of the tenant's own, when no placement or file uses it.";
    private const string TestSummary = "Try the connection: with a bucket, head it and write, read and delete a probe object; without, list the buckets.";
    private const string BucketsSummary = "The connection's buckets, with the placements that write to each.";
    private const string CreateBucketSummary = "Make a bucket: public access blocked, and encryption, versioning, object lock and tags as asked. Returns what was applied, step by step.";
    private const string AttachSummary = "Make a connection's bucket the place where a tier's new files go; files already written stay where they are.";

    // A null tenant: the caller's own tenant. Otherwise a platform admin names it.
    private static Task<Results<Ok<IReadOnlyList<ConnectionDto>>, ProblemHttpResult>> List(HttpContext h, string? tenant, CancellationToken ct) =>
        Run<Ok<IReadOnlyList<ConnectionDto>>>(h, tenant, async s => (await s.Send(new ListConnectionsOfTenantQuery(), ct)).ToOkResult());

    private static Task<Results<Ok<ConnectionDto>, ProblemHttpResult>> Create(HttpContext h, string? tenant, CreateConnectionRequest r, CancellationToken ct) =>
        Run<Ok<ConnectionDto>>(h, tenant, async s => (await s.Send(new CreateConnectionCommand(r.Name, r.Provider, r.ServiceUrl, r.Region, r.ForcePathStyle, r.PublicUrl,
            r.StorageClass, r.Mode, r.AccessKey, r.SecretKey, r.RoleArn, r.ExternalId), ct)).ToOkResult());

    private static Task<Results<Ok<ConnectionDto>, ProblemHttpResult>> Update(HttpContext h, string? tenant, string connection, UpdateConnectionRequest r, CancellationToken ct) =>
        Run<Ok<ConnectionDto>>(h, tenant, async s => (await s.Send(new UpdateConnectionCommand(connection, r.Provider, r.ServiceUrl, r.Region, r.ForcePathStyle, r.PublicUrl,
            r.StorageClass, r.Mode, r.RoleArn, r.ExternalId), ct)).ToOkResult());

    private static Task<Results<Ok<ConnectionDto>, ProblemHttpResult>> Rotate(HttpContext h, string? tenant, string connection, RotateKeysRequest r, CancellationToken ct) =>
        Run<Ok<ConnectionDto>>(h, tenant, async s => (await s.Send(new RotateConnectionKeysCommand(connection, r.AccessKey, r.SecretKey, r.Bucket), ct)).ToOkResult());

    private static Task<Results<NoContent, ProblemHttpResult>> Delete(HttpContext h, string? tenant, string connection, CancellationToken ct) =>
        Run<NoContent>(h, tenant, async s => (await s.Send(new DeleteConnectionCommand(connection), ct)).ToNoContentResult());

    private static Task<Results<Ok<ConnectionProbeDto>, ProblemHttpResult>> Test(HttpContext h, string? tenant, string connection, string? bucket, CancellationToken ct) =>
        Run<Ok<ConnectionProbeDto>>(h, tenant, async s => (await s.Send(new ProbeConnectionCommand(connection, bucket), ct)).ToOkResult());

    private static Task<Results<Ok<IReadOnlyList<BucketDto>>, ProblemHttpResult>> Buckets(HttpContext h, string? tenant, string connection, CancellationToken ct) =>
        Run<Ok<IReadOnlyList<BucketDto>>>(h, tenant, async s => (await s.Send(new ListBucketsQuery(connection), ct)).ToOkResult());

    private static Task<Results<Ok<BucketCreatedDto>, ProblemHttpResult>> CreateBucket(HttpContext h, string? tenant, string connection, CreateConnectionBucketRequest r, CancellationToken ct) =>
        Run<Ok<BucketCreatedDto>>(h, tenant, async s => (await s.Send(new CreateBucketWithOptionsCommand(connection, r.Name, r.Options ?? new BucketCreateOptions()), ct)).ToOkResult());

    private static Task<Results<Ok<PlacementDto>, ProblemHttpResult>> Attach(HttpContext h, string? tenant, AttachRequest r, CancellationToken ct) =>
        Run<Ok<PlacementDto>>(h, tenant, async s => (await s.Send(new AttachConnectionCommand(r.Tier, r.Connection, r.Bucket, r.Prefix), ct)).ToOkResult());

    private static Task<Results<T, ProblemHttpResult>> Run<T>(HttpContext http, string? tenant, Func<ISender, Task<Results<T, ProblemHttpResult>>> run) where T : IResult =>
        tenant is null ? run(http.RequestServices.GetRequiredService<ISender>()) : BucketEndpoints.InTenantAsync(http, tenant, run);
}
