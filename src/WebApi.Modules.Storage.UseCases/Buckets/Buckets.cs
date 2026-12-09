using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;

// Platform admins (platform.modules.manage, checked by the routes): connections and their buckets. No tenant needed.

public sealed record ListConnectionsQuery : IQuery<Result<IReadOnlyList<ConnectionDto>>>;

public sealed class ListConnectionsHandler(IBucketAdmin admin, IPlacementCensus census)
    : IQueryHandler<ListConnectionsQuery, Result<IReadOnlyList<ConnectionDto>>>
{
    public async ValueTask<Result<IReadOnlyList<ConnectionDto>>> Handle(ListConnectionsQuery query, CancellationToken ct)
    {
        var uses = await census.AllAsync(ct);
        return (await admin.ConnectionsAsync(ct))
            .Select(c => c with { UsedBy = BucketAudit.UsersOf(uses, c.Name, null) })
            .ToList();
    }
}

public sealed record TestConnectionCommand(string Connection) : ICommand<Result<ConnectionTestDto>>;

public sealed class TestConnectionHandler(IBucketAdmin admin) : ICommandHandler<TestConnectionCommand, Result<ConnectionTestDto>>
{
    public async ValueTask<Result<ConnectionTestDto>> Handle(TestConnectionCommand command, CancellationToken ct) =>
        await admin.TestAsync(command.Connection, ct);
}

public sealed record ListBucketsQuery(string Connection) : IQuery<Result<IReadOnlyList<BucketDto>>>;

public sealed class ListBucketsHandler(IBucketAdmin admin, IPlacementCensus census) : IQueryHandler<ListBucketsQuery, Result<IReadOnlyList<BucketDto>>>
{
    public async ValueTask<Result<IReadOnlyList<BucketDto>>> Handle(ListBucketsQuery query, CancellationToken ct)
    {
        var listed = await admin.ListAsync(query.Connection, ct);
        if (!listed.IsSuccess) return listed.As<IReadOnlyList<BucketDto>>();
        var uses = await census.AllAsync(ct);
        return listed.Value.OrderBy(b => b.Name, StringComparer.Ordinal)
            .Select(b => new BucketDto(b.Name, b.CreatedAt, BucketAudit.UsersOf(uses, query.Connection, b.Name)))
            .ToList();
    }
}

public sealed record CreateBucketCommand(string Connection, string Bucket) : ICommand<Result<BucketDto>>;

public sealed class CreateBucketHandler(IBucketAdmin admin, BucketAudit audit) : ICommandHandler<CreateBucketCommand, Result<BucketDto>>
{
    public async ValueTask<Result<BucketDto>> Handle(CreateBucketCommand command, CancellationToken ct)
    {
        var name = (command.Bucket ?? "").Trim();
        if (BucketNames.Problem(name) is { } problem) return Result<BucketDto>.Invalid(new ValidationError(problem));
        var created = await admin.CreateAsync(command.Connection, name, ct);
        if (!created.IsSuccess) return created.As<BucketDto>();
        audit.Done("created bucket", command.Connection, name);
        return new BucketDto(name, DateTimeOffset.UtcNow, []);
    }
}

public sealed record DeleteBucketCommand(string Connection, string Bucket) : ICommand<Result>;

public sealed class DeleteBucketHandler(IBucketAdmin admin, IPlacementCensus census, BucketAudit audit) : ICommandHandler<DeleteBucketCommand, Result>
{
    public async ValueTask<Result> Handle(DeleteBucketCommand command, CancellationToken ct)
    {
        var users = BucketAudit.UsersOf(await census.AllAsync(ct), command.Connection, command.Bucket);
        if (users.Count > 0)
            return Result.Conflict($"New files go to this bucket ({string.Join(", ", users)}): point those placements elsewhere first.");
        var deleted = await admin.DeleteAsync(command.Connection, command.Bucket, ct);
        if (deleted.IsSuccess) audit.Done("deleted bucket", command.Connection, command.Bucket);
        return deleted;
    }
}

public sealed record GetBucketAccessQuery(string Connection, string Bucket) : IQuery<Result<BucketAccessDto>>;

public sealed class GetBucketAccessHandler(IBucketAdmin admin) : IQueryHandler<GetBucketAccessQuery, Result<BucketAccessDto>>
{
    public async ValueTask<Result<BucketAccessDto>> Handle(GetBucketAccessQuery query, CancellationToken ct) =>
        await admin.GetAccessAsync(query.Connection, query.Bucket, ct);
}

/// <summary>
/// Makes a bucket private (removes its policy) or public-read. Public-read opens every object to anyone who knows its
/// key, private folders' files included, for as long as the policy stays; Storage never needs it (its public folders
/// are served by <c>/api/storage/public/...</c>), so it needs <paramref name="Confirm"/> set to the bucket's name.
/// </summary>
public sealed record SetBucketAccessCommand(string Connection, string Bucket, BucketAccess Access, string? Confirm) : ICommand<Result<BucketAccessDto>>;

public sealed class SetBucketAccessHandler(IBucketAdmin admin, BucketAudit audit) : ICommandHandler<SetBucketAccessCommand, Result<BucketAccessDto>>
{
    public async ValueTask<Result<BucketAccessDto>> Handle(SetBucketAccessCommand command, CancellationToken ct)
    {
        if (command.Access == BucketAccess.Custom)
            return Result<BucketAccessDto>.Invalid(new ValidationError("Choose Private or PublicRead; a custom policy is set on the server itself."));
        var publicRead = command.Access == BucketAccess.PublicRead;
        if (publicRead && !string.Equals(command.Confirm?.Trim(), command.Bucket, StringComparison.Ordinal))
            return Result<BucketAccessDto>.Invalid(new ValidationError("Type the bucket's name to confirm making every file in it public."));
        var set = await admin.SetPublicReadAsync(command.Connection, command.Bucket, publicRead, ct);
        if (!set.IsSuccess) return set.As<BucketAccessDto>();
        audit.Done(publicRead ? "made bucket public-read" : "made bucket private", command.Connection, command.Bucket);
        return await admin.GetAccessAsync(command.Connection, command.Bucket, ct);
    }
}

public sealed record SetBucketCorsCommand(string Connection, string Bucket, IReadOnlyList<string> Origins) : ICommand<Result<BucketAccessDto>>;

public sealed class SetBucketCorsHandler(IBucketAdmin admin, BucketAudit audit) : ICommandHandler<SetBucketCorsCommand, Result<BucketAccessDto>>
{
    public async ValueTask<Result<BucketAccessDto>> Handle(SetBucketCorsCommand command, CancellationToken ct)
    {
        var origins = CorsOrigins.Normalize(command.Origins, out var problem);
        if (problem is not null) return Result<BucketAccessDto>.Invalid(new ValidationError(problem));
        var set = await admin.SetCorsAsync(command.Connection, command.Bucket, origins, ct);
        if (!set.IsSuccess) return set.As<BucketAccessDto>();
        audit.Done($"set CORS origins [{string.Join(", ", origins)}] of bucket", command.Connection, command.Bucket);
        return await admin.GetAccessAsync(command.Connection, command.Bucket, ct);
    }
}

// The tenant's placement (where its new files go). Read: storage.admin or a platform admin; set: platform admins.

/// <summary>A tenant's own placement setting (null values: the host's).</summary>
public sealed record OwnPlacementDto(string? Connection, string? Bucket, string? Prefix, long? Quota, DateTimeOffset UpdatedAt, string UpdatedBy)
{
    public string? CoolConnection { get; init; }
    public string? CoolBucket { get; init; }
    public string? CoolPrefix { get; init; }
    public string? ArchiveConnection { get; init; }
    public string? ArchiveBucket { get; init; }
    public string? ArchivePrefix { get; init; }
    public string? DeepConnection { get; init; }
    public string? DeepBucket { get; init; }
    public string? DeepPrefix { get; init; }
}

/// <summary>
/// Where the tenant's new files go and its quota, as they apply (<see cref="Own"/> over the host's settings), with what it
/// keeps (<see cref="Used"/>, <see cref="Pending"/> uploads) and the tiers it can use.
/// </summary>
public sealed record PlacementDto(string TenantId, string Connection, string ConnectionKind, string? Bucket, string? Prefix, long? Quota,
    long Used, long Pending, IReadOnlyList<string> Tiers, OwnPlacementDto? Own)
{
    /// <summary>Where the Cool and Archive tiers write, when they are set (the tenant's own or the host's): connection|bucket|prefix.</summary>
    public string? CoolLocation { get; init; }
    public string? ArchiveLocation { get; init; }
    public string? DeepLocation { get; init; }
}

public sealed record GetPlacementQuery : IQuery<Result<PlacementDto>>;

public sealed class GetPlacementHandler(IStorageStore store, ITenantContext tenant, IOptions<StorageOptions> options, IBucketAdmin admin)
    : IQueryHandler<GetPlacementQuery, Result<PlacementDto>>
{
    public async ValueTask<Result<PlacementDto>> Handle(GetPlacementQuery query, CancellationToken ct)
    {
        var tenantId = tenant.Required.Id;
        var own = await store.PlacementSettingAsync(ct);
        var placement = StoragePlacements.Merge(options.Value.PlacementOf(tenantId), own);
        var (used, pending) = await store.UsageAsync(ct);
        var connection = string.IsNullOrWhiteSpace(placement.Connection) ? BlobLocations.LocalDisk : placement.Connection.Trim();
        var kind = (await admin.ConnectionsAsync(ct)).FirstOrDefault(c => c.Name.Equals(connection, StringComparison.OrdinalIgnoreCase))?.Kind ?? "Unknown";
        var tiers = Enum.GetValues<Core.BlobAggregate.StorageTier>().Where(t => placement.LocationOf(t) is not null).Select(t => t.ToString()).ToList();
        return new PlacementDto(tenantId, connection, kind, kind == "Disk" ? null : placement.Bucket, kind == "Disk" ? null : BlobLocations.NormalizePrefix(placement.Prefix),
            placement.Limit, used, pending, tiers,
            own is null ? null : new OwnPlacementDto(own.Connection, own.Bucket, own.Prefix, own.Quota, own.UpdatedAt, own.UpdatedBy)
            {
                CoolConnection = own.CoolConnection, CoolBucket = own.CoolBucket, CoolPrefix = own.CoolPrefix,
                ArchiveConnection = own.ArchiveConnection, ArchiveBucket = own.ArchiveBucket, ArchivePrefix = own.ArchivePrefix,
                DeepConnection = own.DeepConnection, DeepBucket = own.DeepBucket, DeepPrefix = own.DeepPrefix
            })
        {
            CoolLocation = placement.LocationOf(Core.BlobAggregate.StorageTier.Cool),
            ArchiveLocation = placement.LocationOf(Core.BlobAggregate.StorageTier.Archive),
            DeepLocation = placement.LocationOf(Core.BlobAggregate.StorageTier.Deep)
        };
    }
}

/// <summary>
/// Sets the tenant's own placement. <paramref name="Connection"/> must be configured ("local": the module's disk, no
/// bucket); an S3 connection needs a bucket that exists. Empty values fall back on the host's settings; all empty
/// removes the setting. Files already written stay where they are.
/// </summary>
public sealed record SetPlacementCommand(string? Connection, string? Bucket, string? Prefix, long? Quota) : ICommand<Result<PlacementDto>>;

public sealed class SetPlacementHandler(IStorageStore store, IBucketAdmin admin, ITenantContext tenant, IOptions<StorageOptions> options,
    BucketAudit audit, TimeProvider clock, ISender sender) : ICommandHandler<SetPlacementCommand, Result<PlacementDto>>
{
    public async ValueTask<Result<PlacementDto>> Handle(SetPlacementCommand command, CancellationToken ct)
    {
        var connection = Blank(command.Connection);
        var bucket = Blank(command.Bucket);
        if (connection is not null)
        {
            var known = (await admin.ConnectionsAsync(ct)).FirstOrDefault(c => c.Name.Equals(connection, StringComparison.OrdinalIgnoreCase));
            if (known is null) return Invalid($"The connection '{connection}' is not configured (Storage:Connections:{connection}).");
            connection = known.Name;
            if (known.Kind == "Disk" && bucket is not null) return Invalid("The module's own disk has no buckets: leave the bucket empty.");
            if (known.Kind == "S3" && bucket is null) return Invalid("Choose a bucket of this connection.");
        }
        if (bucket is not null)
        {
            if (BucketNames.Problem(bucket) is { } problem) return Invalid(problem);
            var on = connection ?? options.Value.PlacementOf(tenant.Required.Id).Connection;
            if (string.IsNullOrWhiteSpace(on) || on.Equals(BlobLocations.LocalDisk, StringComparison.OrdinalIgnoreCase))
                return Invalid("The module's own disk has no buckets: choose a connection.");
            var exists = await admin.ExistsAsync(on, bucket, ct);
            if (!exists.IsSuccess) return exists.As<PlacementDto>();
            if (!exists.Value) return Invalid($"The bucket '{bucket}' does not exist on '{on}': create it first.");
        }

        var now = clock.GetUtcNow();
        var by = audit.Actor;
        var own = await store.PlacementSettingAsync(ct);
        var before = Describe(own);
        try
        {
            if (connection is null && bucket is null && Blank(command.Prefix) is null && command.Quota is null && own?.HasTiers != true)
            {
                if (own is not null) store.Remove(own);
                own = null;
            }
            else
            {
                if (own is null) store.Add(own = PlacementSetting.Create(by, now));
                own.Set(connection, bucket, command.Prefix, command.Quota, by, now);
                BlobLocations.Of(StoragePlacements.Merge(options.Value.PlacementOf(tenant.Required.Id), own)); // too long throws
            }
        }
        catch (Exception e) when (e is DomainException or InvalidOperationException)
        {
            return Invalid(e.Message);
        }
        var after = Describe(own);
        if (before != after)
        {
            store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.PlacementChanged, Guid.Empty, ItemKind.Folder, "placement", null, null, by, now,
                $"{before} -> {after}")));
            await store.SaveAsync(ct);
            audit.Done($"set the placement of tenant {tenant.Required.Id}: {before} -> {after}", connection ?? "", bucket ?? "");
        }
        return await sender.Send(new GetPlacementQuery(), ct);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Describe(PlacementSetting? own) => own is null
        ? "(host settings)"
        : $"{own.Connection ?? "*"}|{own.Bucket ?? "*"}|{own.Prefix ?? "*"} quota={own.Quota?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "*"}";

    private static Result<PlacementDto> Invalid(string message) => Result<PlacementDto>.Invalid(new ValidationError(message));
}

/// <summary>
/// Who used the bucket admin (logged under <c>soft.square.net.WebApi.Modules.Storage.Audit</c>, with the caller's id),
/// and which placements write where.
/// </summary>
public sealed class BucketAudit(IAccessScopes access, ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.Audit");

    /// <summary>The caller, and the person really acting when the caller is impersonated ("mona (by ahmed)").</summary>
    public string Actor => access.ActorId is { Length: > 0 } actor ? $"{access.UserId ?? "system"} (by {actor})" : access.UserId ?? "system";

    public void Done(string what, string connection, string bucket) =>
        _log.LogInformation("Storage admin {Actor} {What} {Connection}/{Bucket}.", Actor, what, connection, bucket);

    /// <summary>The placements writing to a connection (any bucket when <paramref name="bucket"/> is null).</summary>
    public static IReadOnlyList<string> UsersOf(IReadOnlyList<PlacementUse> uses, string connection, string? bucket) =>
        uses.Where(u => string.Equals(u.Connection?.Trim(), connection, StringComparison.OrdinalIgnoreCase)
                        && (bucket is null || string.Equals(u.Bucket?.Trim(), bucket, StringComparison.Ordinal)))
            .Select(u => u.Who).Distinct().ToList();
}
