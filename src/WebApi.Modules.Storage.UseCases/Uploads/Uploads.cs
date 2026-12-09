using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Uploads;

/// <summary>An upload in progress: send the chunk at <see cref="Received"/>, <see cref="ChunkSize"/> bytes (the last may be shorter).</summary>
public sealed record UploadDto(Guid Id, Guid FolderId, string Name, long Size, int ChunkSize, long Received, NameConflict Conflict, DateTimeOffset ExpiresAt)
{
    public static UploadDto From(UploadSession s) => new(s.Id, s.FolderId, s.Name, s.Size, s.ChunkSize, s.Received, s.Conflict, s.ExpiresAt);
}

/// <summary>
/// Starts an upload into a folder (Create files). A taken name with <see cref="NameConflict.Fail"/> is refused now, so
/// the client can ask "Replace or skip?" before sending any bytes; the choice is checked again at completion.
/// </summary>
public sealed record StartUploadCommand(Guid FolderId, string Name, long Size, string? ContentType, NameConflict Conflict) : ICommand<Result<UploadDto>>;

public sealed class StartUploadHandler(IStorageStore store, ItemAccess access, StorageCaller caller, IBlobStores stores, ITenantContext tenant,
    IOptions<StorageOptions> options, QuotaGate? gate = null) : ICommandHandler<StartUploadCommand, Result<UploadDto>>
{
    public async ValueTask<Result<UploadDto>> Handle(StartUploadCommand command, CancellationToken ct)
    {
        var folder = await access.ReachAsync(command.FolderId, StorageRights.CreateFiles, ct);
        if (!folder.IsSuccess) return folder.As<UploadDto>();
        if (!folder.Value.Item.IsFolder) return Result<UploadDto>.Invalid(new ValidationError("Files can only be uploaded into a folder."));

        var name = ItemNames.Require(command.Name);
        if (command.Conflict == NameConflict.Fail && await store.ChildByNameAsync(folder.Value.Item.Id, name, ct) is not null)
            return Result<UploadDto>.Conflict(StorageMessages.NameTaken(name));

        var settings = options.Value;
        var tenantId = tenant.Required.Id;
        // A folder (an archive collection) may have a placement of its own; its quota is still the tenant's.
        var (placement, placementId) = await FolderPlacements.ResolveAsync(store, settings, tenantId, folder.Value.Chain, ct);
        if (placement.Limit is { } quota)
        {
            // Files kept (every version, a blob shared by copies once) and uploads under way count.
            var usage = await store.UsageAsync(ct);
            if (usage.Used + usage.Pending + command.Size > quota) return Result<UploadDto>.Conflict(StorageMessages.QuotaExceeded(quota));
        }

        // The unit's and the person's quotas (and the tenant's as a node): the bytes are reserved now, so parallel uploads cannot all pass.
        Guid? unit = null;
        if (gate is not null)
        {
            var reserved = await gate.ReserveUploadAsync(folder.Value.Chain, caller.UserId, command.Size, ct);
            if (!reserved.IsSuccess) return reserved.As<UploadDto>();
            unit = reserved.Value;
        }

        var location = BlobLocations.Of(placement);
        var blobs = stores.Get(location);
        var key = Blob.NewKey(tenantId, caller.Now);
        var session = UploadSession.Start(folder.Value.Item.Id, name, command.ContentType, command.Size,
            Math.Max(settings.ChunkSize, blobs.MinPartSize), settings.MaxFileSize, command.Conflict, key, location, caller.UserId, caller.Now,
            settings.UploadLifetime);
        session.Reserved(unit);
        session.PlacedBy(placementId);
        try
        {
            session.UseProviderUpload(await blobs.StartUploadAsync(key, session.ContentType, ct));
            store.Add(session);
            await store.SaveAsync(ct);
        }
        catch
        {
            if (gate is not null) await gate.ReleaseUploadAsync(unit, caller.UserId, command.Size, CancellationToken.None);
            throw;
        }
        return UploadDto.From(session);
    }
}

/// <summary>Where an upload stands (resume after a lost connection or a reload).</summary>
public sealed record GetUploadQuery(Guid Id) : IQuery<Result<UploadDto>>;

public sealed class GetUploadHandler(IStorageStore store, StorageCaller caller) : IQueryHandler<GetUploadQuery, Result<UploadDto>>
{
    public async ValueTask<Result<UploadDto>> Handle(GetUploadQuery query, CancellationToken ct)
    {
        var session = await Sessions.MineAsync(store, caller, query.Id, ct);
        return session.IsSuccess ? UploadDto.From(session.Value) : session.As<UploadDto>();
    }
}

/// <summary>One chunk, at the offset the session expects.</summary>
public sealed record WriteChunkCommand(Guid Id, long Offset, long Length, Stream Data) : ICommand<Result<UploadDto>>;

public sealed class WriteChunkHandler(IStorageStore store, StorageCaller caller, IBlobStores stores) : ICommandHandler<WriteChunkCommand, Result<UploadDto>>
{
    public async ValueTask<Result<UploadDto>> Handle(WriteChunkCommand command, CancellationToken ct)
    {
        var found = await Sessions.MineAsync(store, caller, command.Id, ct);
        if (!found.IsSuccess) return found.As<UploadDto>();
        var session = found.Value;
        int part;
        try { part = session.CheckChunk(command.Offset, command.Length, caller.UserId, caller.Now); }
        catch (DomainException e) { return Result<UploadDto>.Conflict(e.Message); }

        var receipt = await stores.Get(session.Location ?? "").WritePartAsync(session.BlobKey, session.ProviderUploadId, part, command.Offset, command.Data, command.Length, ct);
        session.ChunkStored(command.Length, receipt);
        await store.SaveAsync(ct);
        return UploadDto.From(session);
    }
}

/// <summary>
/// Completes an upload: the blob is made, and the file appears in the folder (or, with Replace, becomes the existing
/// file's new version, which needs Write data on that file). Rights are checked again, as they may have changed.
/// </summary>
public sealed record CompleteUploadCommand(Guid Id) : ICommand<Result<ItemDto>>;

public sealed class CompleteUploadHandler(IStorageStore store, ItemAccess access, StorageCaller caller, IBlobStores stores, IFileScanner scanner,
    IStorageWork work, ITenantContext tenant, IOptions<StorageOptions> options, QuotaGate? quota = null)
    : ICommandHandler<CompleteUploadCommand, Result<ItemDto>>
{
    public async ValueTask<Result<ItemDto>> Handle(CompleteUploadCommand command, CancellationToken ct)
    {
        var found = await Sessions.MineAsync(store, caller, command.Id, ct);
        if (!found.IsSuccess) return found.As<ItemDto>();
        var session = found.Value;
        if (!session.IsComplete) return Result<ItemDto>.Conflict($"The upload has {session.Received:N0} of {session.Size:N0} bytes.");

        var folder = await access.ReachAsync(session.FolderId, StorageRights.CreateFiles, ct);
        if (!folder.IsSuccess) return folder.As<ItemDto>();

        var me = caller.UserId;
        var now = caller.Now;
        var version = FileVersion.Create(session.BlobKey, session.Size, session.ContentType, me, now);
        // With a scanner the new bytes wait for it; images get a thumbnail (after the scan).
        var scan = scanner.Enabled ? ScanStatus.Pending : ScanStatus.Clean;
        var thumbnail = Thumbnails.Supports(version.ContentType, version.Size, options.Value);
        Item file;
        var existing = await store.ChildByNameAsync(session.FolderId, session.Name, ct);
        if (existing is not null && session.Conflict == NameConflict.Replace)
        {
            if (existing.IsFolder) return Result<ItemDto>.Conflict($"'{existing.Name}' is a folder; it cannot be replaced by a file.");
            if (!(await access.RightsOnChildAsync(folder.Value, existing, ct)).HasFlag(StorageRights.CreateFiles))
                return Result<ItemDto>.Forbidden(StorageMessages.Denied);
            // The office editor's saves would overwrite (or lose) these bytes: not while a document is open for editing.
            if (await store.WopiLockAsync(existing.Id, ct) is { } locked && !locked.IsExpired(now))
                return Result<ItemDto>.Conflict($"'{existing.Name}' is open for editing in the office editor; try again when it is closed.");
            existing.AddVersion(version, me, now, scan);
            file = existing;
        }
        else
        {
            var name = await FreeNames.FindAsync(store, session.FolderId, session.Name, session.Conflict == NameConflict.KeepBoth,
                (n, i) => ItemNames.Numbered(n, i, isFolder: false), ct);
            if (name is null) return Result<ItemDto>.Conflict(StorageMessages.NameTaken(session.Name));
            file = Item.CreateFile(folder.Value.Item, name, me, version, now, scan);
            store.Add(file);
        }

        var blobStore = stores.Get(session.Location ?? "");
        await blobStore.CompleteUploadAsync(session.BlobKey, session.ProviderUploadId, session.PartReceipts, session.Size, ct);
        var hash = await HashAsync(blobStore, session, ct);
        store.Add(Blob.Create(session.BlobKey, session.Location ?? "", session.Size, now, scan == ScanStatus.Pending, thumbnail, hash, session.PlacementId));
        store.Remove(session);
        await store.SaveAsync(ct);
        if (quota is not null) await quota.CommitUploadAsync(session.UnitId, session.CreatedBy, session.Size, ct);
        if (scan == ScanStatus.Pending || thumbnail) work.Notify(tenant.Required.Id);
        return ItemDto.From(file, await access.RightsOnChildAsync(folder.Value, file, ct));
    }

    /// <summary>
    /// The SHA-256 of the bytes just written, read back from the store (uploads up to <see cref="FixitySettings.HashOnWriteMaxBytes"/>;
    /// bigger ones, and a store that cannot be read right now, are left to the fixity job's first pass) and checked against the size.
    /// </summary>
    private async Task<string?> HashAsync(IBlobStore blobStore, UploadSession session, CancellationToken ct)
    {
        if (session.Size > options.Value.Fixity.HashOnWriteMaxBytes) return null;
        try
        {
            return await BlobHashing.HashAsync(blobStore, session.BlobKey, ct) is { } read && read.Length == session.Size ? read.Sha256 : null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}

/// <summary>Cancels an upload and drops its bytes.</summary>
public sealed record CancelUploadCommand(Guid Id) : ICommand<Result>;

public sealed class CancelUploadHandler(IStorageStore store, StorageCaller caller, IBlobStores stores, QuotaGate? quota = null) : ICommandHandler<CancelUploadCommand, Result>
{
    public async ValueTask<Result> Handle(CancelUploadCommand command, CancellationToken ct)
    {
        var found = await Sessions.MineAsync(store, caller, command.Id, ct);
        if (!found.IsSuccess) return Result.NotFound([.. found.Errors]);
        await stores.Get(found.Value.Location ?? "").AbortUploadAsync(found.Value.BlobKey, found.Value.ProviderUploadId, ct);
        store.Remove(found.Value);
        await store.SaveAsync(ct);
        if (quota is not null) await quota.ReleaseUploadAsync(found.Value.UnitId, found.Value.CreatedBy, found.Value.Size, ct);
        return Result.Success();
    }
}

internal static class Sessions
{
    /// <summary>The caller's own upload session (another user's is "not found").</summary>
    public static async Task<Result<UploadSession>> MineAsync(IStorageStore store, StorageCaller caller, Guid id, CancellationToken ct)
    {
        var session = await store.UploadAsync(id, ct);
        return session is null || session.CreatedBy != caller.UserId
            ? Result<UploadSession>.NotFound("The upload does not exist or has expired.")
            : session;
    }
}
