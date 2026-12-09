using System.Text;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;

// A tenant's own connections (storage.connections, or a platform admin working inside the tenant). The secret key goes in
// (create, replace keys), is kept encrypted through ISecretVault, and never comes out: no query, event, log line or
// result carries it. Every write here is refused while someone acts as another user (the permissions are blocked then).

/// <summary>Why a tenant's own connection cannot be made or changed.</summary>
internal static class ConnectionGuard
{
    public static Result<T>? NeedsTenant<T>(ITenantContext tenant) =>
        string.IsNullOrEmpty(tenant.TenantId) ? Result<T>.Invalid(new ValidationError("Connections belong to a tenant: open this page inside one.")) : null;

    public static Result<T> Invalid<T>(string message) => Result<T>.Invalid(new ValidationError(message));
}

/// <summary>The connections as the page shows them: no secret, ever (<see cref="ConnectionDto.HasSecretKey"/> and the masked access key only).</summary>
public sealed record ListConnectionsOfTenantQuery : IQuery<Result<IReadOnlyList<ConnectionDto>>>;

public sealed class ListConnectionsOfTenantHandler(IBucketAdmin admin, IPlacementCensus census)
    : IQueryHandler<ListConnectionsOfTenantQuery, Result<IReadOnlyList<ConnectionDto>>>
{
    public async ValueTask<Result<IReadOnlyList<ConnectionDto>>> Handle(ListConnectionsOfTenantQuery query, CancellationToken ct)
    {
        var uses = await census.AllAsync(ct);
        return (await admin.ConnectionsAsync(ct))
            .Select(c => c with { UsedBy = BucketAudit.UsersOf(uses, c.Name, null) })
            .ToList();
    }
}

/// <summary>
/// Makes a tenant's own connection. <paramref name="SecretKey"/> is write-only (Keys mode): it is protected at once and
/// cannot be read again. Host identity and AssumeRole keep nothing secret.
/// </summary>
public sealed record CreateConnectionCommand(string Name, ConnectionProvider Provider, string? ServiceUrl, string? Region, bool ForcePathStyle,
    string? PublicUrl, string? StorageClass, CredentialMode Mode, string? AccessKey, string? SecretKey, string? RoleArn, string? ExternalId)
    : ICommand<Result<ConnectionDto>>
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Name = {Name}, Provider = {Provider}, Mode = {Mode}, SecretKey = {(SecretKey is null ? "" : SecretRedactor.Mask)}");
        return true;
    }
}

public sealed class CreateConnectionHandler(IStorageStore store, IBucketAdmin admin, ITenantContext tenant, BucketAudit audit, TimeProvider clock,
    IConnectionCache cache, ISecretVault? vault = null) : ICommandHandler<CreateConnectionCommand, Result<ConnectionDto>>
{
    public async ValueTask<Result<ConnectionDto>> Handle(CreateConnectionCommand command, CancellationToken ct)
    {
        if (ConnectionGuard.NeedsTenant<ConnectionDto>(tenant) is { } none) return none;
        var tenantId = tenant.TenantId!;
        var name = (command.Name ?? "").Trim().ToLowerInvariant();
        if (ConnectionSetting.NameProblem(name) is { } problem) return ConnectionGuard.Invalid<ConnectionDto>(problem);
        if (await store.ConnectionSettingAsync(name, ct) is not null) return Result<ConnectionDto>.Conflict($"This tenant already has a connection '{name}'.");
        if (command.Mode == CredentialMode.Keys && string.IsNullOrEmpty(command.SecretKey))
            return ConnectionGuard.Invalid<ConnectionDto>("Keys need a secret key.");
        if (command.Mode == CredentialMode.Keys && vault is null)
            return ConnectionGuard.Invalid<ConnectionDto>("This host keeps no secrets (no secret vault): use the server's identity or a role instead.");

        var now = clock.GetUtcNow();
        var by = audit.Actor;
        ConnectionSetting setting;
        string? secretRef = null;
        try
        {
            setting = ConnectionSetting.Create(name, command.Provider, command.ServiceUrl, command.Region, command.ForcePathStyle, command.PublicUrl,
                command.StorageClass, command.Mode, command.AccessKey, command.RoleArn, command.ExternalId, by, now);
            if (command.Mode == CredentialMode.Keys)
            {
                secretRef = await vault!.StoreAsync(ConnectionSecrets.ScopeOf(tenantId, setting.Id), command.SecretKey!, ct);
                setting.SetKeys(command.AccessKey!, secretRef, rotation: false, by, now);
            }
        }
        catch (DomainException e)
        {
            return ConnectionGuard.Invalid<ConnectionDto>(e.Message);
        }
        store.Add(setting);
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.ConnectionCreated, Guid.Empty, ItemKind.Folder, setting.Name, null, null, by, now,
            $"{setting.Provider}, {setting.Mode}")));
        await store.SaveAsync(ct);
        cache.Invalidate(tenantId);
        audit.Done($"created connection ({setting.Provider}, {setting.Mode}, key {Masked(setting.AccessKey)}) of tenant {tenantId}", setting.Name, "");
        return await Show.OneAsync(admin, setting.Name, ct);
    }

    internal static string Masked(string? accessKey) => string.IsNullOrEmpty(accessKey) ? "none"
        : accessKey.Length <= 4 ? new string('•', accessKey.Length) : "…" + accessKey[^4..];
}

internal static class Show
{
    public static async Task<Result<ConnectionDto>> OneAsync(IBucketAdmin admin, string name, CancellationToken ct) =>
        (await admin.ConnectionsAsync(ct)).FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } found
            ? found
            : Result<ConnectionDto>.NotFound($"There is no connection '{name}'.");
}

/// <summary>
/// Changes a tenant's own connection: its server, region, public address, storage class and how it signs in. Not its keys
/// (<see cref="RotateConnectionKeysCommand"/>) and not its name. A change away from Keys removes the stored secret.
/// </summary>
public sealed record UpdateConnectionCommand(string Name, ConnectionProvider Provider, string? ServiceUrl, string? Region, bool ForcePathStyle,
    string? PublicUrl, string? StorageClass, CredentialMode Mode, string? RoleArn, string? ExternalId) : ICommand<Result<ConnectionDto>>;

public sealed class UpdateConnectionHandler(IStorageStore store, IBucketAdmin admin, ITenantContext tenant, BucketAudit audit, TimeProvider clock,
    IConnectionCache cache, ISecretVault? vault = null) : ICommandHandler<UpdateConnectionCommand, Result<ConnectionDto>>
{
    public async ValueTask<Result<ConnectionDto>> Handle(UpdateConnectionCommand command, CancellationToken ct)
    {
        if (ConnectionGuard.NeedsTenant<ConnectionDto>(tenant) is { } none) return none;
        var setting = await store.ConnectionSettingAsync(command.Name, ct);
        if (setting is null) return Result<ConnectionDto>.NotFound($"This tenant has no connection '{command.Name}' of its own.");
        if (command.Mode == CredentialMode.Keys && setting.Mode != CredentialMode.Keys)
            return ConnectionGuard.Invalid<ConnectionDto>("To sign in with keys, make a new connection with them.");
        var oldRef = setting.SecretRef;
        var now = clock.GetUtcNow();
        try
        {
            setting.Apply(command.Provider, command.ServiceUrl, command.Region, command.ForcePathStyle, command.PublicUrl, command.StorageClass,
                command.Mode, setting.AccessKey, command.RoleArn, command.ExternalId, audit.Actor, now);
        }
        catch (DomainException e)
        {
            return ConnectionGuard.Invalid<ConnectionDto>(e.Message);
        }
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.ConnectionUpdated, Guid.Empty, ItemKind.Folder, setting.Name, null, null, audit.Actor, now,
            $"{setting.Provider}, {setting.Mode}")));
        await store.SaveAsync(ct);
        if (oldRef is not null && !setting.HasSecret && vault is not null) await vault.DeleteAsync(ConnectionSecrets.ScopeOf(tenant.TenantId!, setting.Id), oldRef, ct);
        cache.Invalidate(tenant.TenantId!);
        audit.Done($"changed connection ({setting.Provider}, {setting.Mode}) of tenant {tenant.TenantId}", setting.Name, "");
        return await Show.OneAsync(admin, setting.Name, ct);
    }
}

/// <summary>
/// Replaces a connection's keys. The new keys are tried first (with <paramref name="Bucket"/>, or the bucket the
/// tenant's placement already uses on this connection) and swapped in only when the probe passes; the old secret is then
/// forgotten. The page reminds the admin to turn the old key off in IAM.
/// </summary>
public sealed record RotateConnectionKeysCommand(string Name, string AccessKey, string SecretKey, string? Bucket) : ICommand<Result<ConnectionDto>>
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Name = {Name}, Bucket = {Bucket}, SecretKey = {SecretRedactor.Mask}");
        return true;
    }
}

public sealed class RotateConnectionKeysHandler(IStorageStore store, IBucketAdmin admin, ITenantContext tenant, BucketAudit audit, TimeProvider clock,
    IConnectionCache cache, ISecretVault? vault = null) : ICommandHandler<RotateConnectionKeysCommand, Result<ConnectionDto>>
{
    public async ValueTask<Result<ConnectionDto>> Handle(RotateConnectionKeysCommand command, CancellationToken ct)
    {
        if (ConnectionGuard.NeedsTenant<ConnectionDto>(tenant) is { } none) return none;
        var tenantId = tenant.TenantId!;
        var setting = await store.ConnectionSettingAsync(command.Name, ct);
        if (setting is null) return Result<ConnectionDto>.NotFound($"This tenant has no connection '{command.Name}' of its own.");
        if (setting.Mode != CredentialMode.Keys) return ConnectionGuard.Invalid<ConnectionDto>("This connection does not use keys.");
        if (string.IsNullOrWhiteSpace(command.AccessKey) || string.IsNullOrEmpty(command.SecretKey)) return ConnectionGuard.Invalid<ConnectionDto>("Enter both the access key and the secret key.");
        if (vault is null) return ConnectionGuard.Invalid<ConnectionDto>("This host keeps no secrets (no secret vault).");

        var own = await store.PlacementSettingAsync(ct);
        var bucket = string.IsNullOrWhiteSpace(command.Bucket)
            ? (own?.Connection is { } c && c.Equals(setting.Name, StringComparison.OrdinalIgnoreCase) ? own.Bucket : null)
            : command.Bucket.Trim();
        var probe = await admin.ProbeKeysAsync(setting.Name, command.AccessKey, command.SecretKey, bucket, ct);
        if (!probe.IsSuccess) return probe.As<ConnectionDto>();
        if (!probe.Value.Ok)
        {
            var failed = probe.Value.Steps.Where(s => s.Status == "failed").Select(s => $"{s.Step}: {s.Message}");
            return ConnectionGuard.Invalid<ConnectionDto>($"The new keys do not work, so nothing was replaced. {string.Join(" ", failed)}");
        }

        var now = clock.GetUtcNow();
        var by = audit.Actor;
        var oldRef = setting.SecretRef;
        string newRef;
        try
        {
            newRef = await vault.StoreAsync(ConnectionSecrets.ScopeOf(tenantId, setting.Id), command.SecretKey, ct);
            setting.SetKeys(command.AccessKey, newRef, rotation: true, by, now);
        }
        catch (DomainException e)
        {
            return ConnectionGuard.Invalid<ConnectionDto>(e.Message);
        }
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.ConnectionRotated, Guid.Empty, ItemKind.Folder, setting.Name, null, null, by, now,
            $"key {CreateConnectionHandler.Masked(setting.AccessKey)}")));
        await store.SaveAsync(ct);
        if (oldRef is not null && oldRef != newRef) await vault.DeleteAsync(ConnectionSecrets.ScopeOf(tenantId, setting.Id), oldRef, ct);
        cache.Invalidate(tenantId);
        audit.Done($"replaced the keys (now {CreateConnectionHandler.Masked(setting.AccessKey)}) of connection of tenant {tenantId}", setting.Name, bucket ?? "");
        return await Show.OneAsync(admin, setting.Name, ct);
    }
}

/// <summary>Removes a tenant's own connection, unless a placement writes to it or a file is still stored through it.</summary>
public sealed record DeleteConnectionCommand(string Name) : ICommand<Result>;

public sealed class DeleteConnectionHandler(IStorageStore store, ITenantContext tenant, BucketAudit audit, TimeProvider clock, IConnectionCache cache,
    ISecretVault? vault = null) : ICommandHandler<DeleteConnectionCommand, Result>
{
    public async ValueTask<Result> Handle(DeleteConnectionCommand command, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(tenant.TenantId)) return Result.Invalid(new ValidationError("Connections belong to a tenant: open this page inside one."));
        var setting = await store.ConnectionSettingAsync(command.Name, ct);
        if (setting is null) return Result.NotFound($"This tenant has no connection '{command.Name}' of its own.");
        var own = await store.PlacementSettingAsync(ct);
        var named = (string? n) => n is not null && n.Equals(setting.Name, StringComparison.OrdinalIgnoreCase);
        if (own is not null && (named(own.Connection) || named(own.CoolConnection) || named(own.ArchiveConnection) || named(own.DeepConnection)))
            return Result.Conflict("New files go through this connection: point the placement elsewhere first.");
        if (await store.AnyFolderPlacementUsesConnectionAsync(setting.Name, ct))
            return Result.Conflict("A folder (a collection) is placed on this connection: point it elsewhere first.");
        if (await store.AnythingAtConnectionAsync(setting.Name, ct))
            return Result.Conflict("Files are still stored through this connection: move them (Move files) before removing it.");
        var now = clock.GetUtcNow();
        var oldRef = setting.SecretRef;
        store.Remove(setting);
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.ConnectionDeleted, Guid.Empty, ItemKind.Folder, setting.Name, null, null, audit.Actor, now)));
        await store.SaveAsync(ct);
        if (oldRef is not null && vault is not null) await vault.DeleteAsync(ConnectionSecrets.ScopeOf(tenant.TenantId!, setting.Id), oldRef, ct);
        cache.Invalidate(tenant.TenantId!);
        audit.Done($"removed connection of tenant {tenant.TenantId}", setting.Name, "");
        return Result.Success();
    }
}

/// <summary>Tries a connection (see <see cref="ConnectionProbeDto"/>); the outcome is logged, with the caller, never with keys.</summary>
public sealed record ProbeConnectionCommand(string Connection, string? Bucket) : ICommand<Result<ConnectionProbeDto>>;

public sealed class ProbeConnectionHandler(IBucketAdmin admin, BucketAudit audit) : ICommandHandler<ProbeConnectionCommand, Result<ConnectionProbeDto>>
{
    public async ValueTask<Result<ConnectionProbeDto>> Handle(ProbeConnectionCommand command, CancellationToken ct)
    {
        var probe = await admin.ProbeAsync(command.Connection, command.Bucket, ct);
        if (probe.IsSuccess) audit.Done(probe.Value.Ok ? "tested (ok)" : "tested (failed)", command.Connection, command.Bucket ?? "");
        return probe;
    }
}

/// <summary>Makes a bucket on a connection with options (see <see cref="BucketCreateOptions"/>); what was applied is returned step by step.</summary>
public sealed record CreateBucketWithOptionsCommand(string Connection, string Bucket, BucketCreateOptions Options) : ICommand<Result<BucketCreatedDto>>;

public sealed class CreateBucketWithOptionsHandler(IBucketAdmin admin, IStorageStore store, ITenantContext tenant, BucketAudit audit, TimeProvider clock)
    : ICommandHandler<CreateBucketWithOptionsCommand, Result<BucketCreatedDto>>
{
    public async ValueTask<Result<BucketCreatedDto>> Handle(CreateBucketWithOptionsCommand command, CancellationToken ct)
    {
        var created = await admin.CreateAsync(command.Connection, command.Bucket, command.Options, ct);
        if (!created.IsSuccess) return created;
        var applied = string.Join(", ", created.Value.Steps.Select(s => $"{s.Step}:{s.Status}"));
        if (!string.IsNullOrEmpty(tenant.TenantId))
        {
            store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.BucketCreated, Guid.Empty, ItemKind.Folder, command.Connection, null, null, audit.Actor,
                clock.GetUtcNow(), Truncate($"{created.Value.Name} ({applied})"))));
            await store.SaveAsync(ct);
        }
        audit.Done($"created bucket with options ({applied})", command.Connection, created.Value.Name);
        return created;
    }

    private static string Truncate(string text) => text.Length <= StorageEvent.DetailLength ? text : text[..StorageEvent.DetailLength];
}

/// <summary>Where a tier's new files go: the connection, a bucket (that exists) and a prefix. Empty connection: back to the host's setting for that tier.</summary>
public sealed record AttachConnectionCommand(StorageTier Tier, string? Connection, string? Bucket, string? Prefix) : ICommand<Result<PlacementDto>>;

public sealed class AttachConnectionHandler(IStorageStore store, IBucketAdmin admin, ITenantContext tenant, BucketAudit audit, TimeProvider clock, ISender sender,
    Blobs.IBlobStores stores)
    : ICommandHandler<AttachConnectionCommand, Result<PlacementDto>>
{
    public async ValueTask<Result<PlacementDto>> Handle(AttachConnectionCommand command, CancellationToken ct)
    {
        if (ConnectionGuard.NeedsTenant<PlacementDto>(tenant) is { } none) return none;
        var connection = string.IsNullOrWhiteSpace(command.Connection) ? null : command.Connection.Trim();
        var bucket = string.IsNullOrWhiteSpace(command.Bucket) ? null : command.Bucket.Trim();
        if (connection is not null)
        {
            var known = (await admin.ConnectionsAsync(ct)).FirstOrDefault(c => c.Name.Equals(connection, StringComparison.OrdinalIgnoreCase));
            if (known is null) return ConnectionGuard.Invalid<PlacementDto>($"There is no connection '{connection}'.");
            connection = known.Name;
            if (known.Kind != "S3") return ConnectionGuard.Invalid<PlacementDto>("Only an S3 connection is attached here.");
            if (Core.CostAggregate.ProviderTiers.Problem(stores.ProviderOf(connection), command.Tier, stores.StorageClassOf(connection)) is { } tierProblem)
                return ConnectionGuard.Invalid<PlacementDto>(tierProblem);
            if (bucket is null) return ConnectionGuard.Invalid<PlacementDto>("Choose a bucket of this connection.");
            if (BucketNames.Problem(bucket) is { } problem) return ConnectionGuard.Invalid<PlacementDto>(problem);
            var exists = await admin.ExistsAsync(connection, bucket, ct);
            if (!exists.IsSuccess) return exists.As<PlacementDto>();
            if (!exists.Value) return ConnectionGuard.Invalid<PlacementDto>($"The bucket '{bucket}' does not exist on '{connection}': create it first.");
        }
        else bucket = null;

        var now = clock.GetUtcNow();
        var by = audit.Actor;
        var own = await store.PlacementSettingAsync(ct);
        var before = Describe(own);
        try
        {
            if (own is null)
            {
                if (connection is null) return await sender.Send(new GetPlacementQuery(), ct);
                store.Add(own = PlacementSetting.Create(by, now));
            }
            if (command.Tier == StorageTier.Hot) own.Set(connection, bucket, command.Prefix, own.Quota, by, now);
            else own.SetTier(command.Tier, connection, bucket, command.Prefix, by, now);
            BlobLocationCheck(own);
            if (own.IsEmpty) { store.Remove(own); own = null; }
        }
        catch (Exception e) when (e is DomainException or InvalidOperationException)
        {
            return ConnectionGuard.Invalid<PlacementDto>(e.Message);
        }
        var after = Describe(own);
        if (before != after)
        {
            store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.PlacementChanged, Guid.Empty, ItemKind.Folder, "placement", null, null, by, now, $"{before} -> {after}")));
            await store.SaveAsync(ct);
            audit.Done($"{(connection is null ? "detached" : "attached")} the {command.Tier} tier of tenant {tenant.TenantId}: {before} -> {after}", connection ?? "", bucket ?? "");
        }
        return await sender.Send(new GetPlacementQuery(), ct);
    }

    private static void BlobLocationCheck(PlacementSetting own) =>
        Blobs.BlobLocations.Of(new BlobPlacement { Connection = own.Connection, Bucket = own.Bucket, Prefix = own.Prefix }); // too long throws

    private static string Describe(PlacementSetting? own) => own is null
        ? "(host settings)"
        : $"hot {own.Connection ?? "*"}|{own.Bucket ?? "*"}|{own.Prefix ?? "*"}, cool {own.CoolConnection ?? "*"}|{own.CoolBucket ?? "*"}|{own.CoolPrefix ?? "*"}, archive {own.ArchiveConnection ?? "*"}|{own.ArchiveBucket ?? "*"}|{own.ArchivePrefix ?? "*"}, deep {own.DeepConnection ?? "*"}|{own.DeepBucket ?? "*"}|{own.DeepPrefix ?? "*"}";
}
