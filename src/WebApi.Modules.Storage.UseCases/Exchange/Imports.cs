using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;

/// <summary>
/// Reads the bytes behind a ticket's link: only addresses of configured storage endpoints (and <see cref="ExchangeSettings.AllowedHosts"/>),
/// over http or https, without following redirects, never to an address that is not public unless the endpoint is configured as that
/// address. The Infrastructure adapter makes the request; a refused address is a <see cref="TicketLinkException"/>.
/// </summary>
public interface ITicketFetcher
{
    /// <summary>Why the link cannot be used, or null. No request is made.</summary>
    Task<string?> CheckAsync(Uri url, CancellationToken ct);

    /// <summary>Opens the link's bytes; throws <see cref="TicketLinkException"/> when the link is refused or its answer is not the file the ticket promised.</summary>
    Task<BlobContent> OpenAsync(Uri url, long expectedSize, CancellationToken ct);
}

/// <summary>A ticket's link was refused (outside the allowed hosts, not public, wrong answer): not worth retrying.</summary>
public sealed class TicketLinkException(string message) : Exception(message);

/// <summary>An import as callers see it.</summary>
public sealed record ImportDto(Guid Id, Guid TicketId, ImportStatus Status, string FileName, long Size, string Sha256, Guid FolderId, string SourceTenant,
    ImportMode? Mode, Guid? ItemId, int Attempts, string? LastError, string RequestedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? FinishedAt)
{
    public static ImportDto From(ImportJob j) => new(j.Id, j.TicketId, j.Status, j.FileName, j.Size, j.Sha256, j.FolderId, j.SourceTenant, j.Mode, j.ItemId,
        j.Attempts, j.LastError, j.RequestedBy, j.CreatedAt, j.UpdatedAt, j.FinishedAt);
}

internal static class ImportPlans
{
    /// <summary>
    /// How the bytes of a ticket reach <paramref name="target"/>: a server-side copy when both sides use the same host connection,
    /// reading the host store when the source connection is the host's, else the ticket's link; null (with the reason) when none works.
    /// </summary>
    public static (ImportMode? Mode, string? Problem) Plan(ExportTicketData data, IBlobStores stores, string target)
    {
        var source = BlobLocations.Parse(data.Location).Connection;
        var readable = data.HostConnection && (source.Length == 0 || stores.OriginOf(source) == ConnectionOrigin.Host);
        if (readable)
        {
            var targetConnection = BlobLocations.Parse(target).Connection;
            return (string.Equals(source, targetConnection, StringComparison.OrdinalIgnoreCase) && source.Length > 0 && stores.OriginOf(targetConnection) == ConnectionOrigin.Host
                ? ImportMode.ServerSideCopy : ImportMode.Streamed, null);
        }
        return data.Url is null
            ? (null, "The ticket's bytes are on a connection only the source tenant has, and the ticket has no link to them.")
            : (ImportMode.Link, null);
    }
}

/// <summary>
/// Starts importing a file version by an export ticket (see <see cref="CreateExportTicketCommand"/>) into a folder: the caller needs
/// Create files on it (Storage admins, and <c>storage.archive-write</c> inside a collection, need no list entry). The ticket must be
/// valid, unexpired, for this tenant (when it names one) and unused: each ticket makes one import, ever. The job runs in the
/// processor (see <see cref="ImportRunner"/>); the bytes are copied (server side when both sides share a connection, else streamed),
/// and their size and SHA-256 must match the ticket's before the file appears.
/// </summary>
public sealed record StartImportCommand(string Ticket, Guid FolderId, string? Name, NameConflict Conflict) : ICommand<Result<ImportDto>>;

public sealed class StartImportHandler(IStorageStore store, ItemAccess access, StorageCaller caller, IBlobStores stores, IExportTickets tickets, ITicketFetcher fetcher,
    ITenantContext tenant, IOptions<StorageOptions> options, IStorageWork work, QuotaGate? gate = null) : ICommandHandler<StartImportCommand, Result<ImportDto>>
{
    public async ValueTask<Result<ImportDto>> Handle(StartImportCommand command, CancellationToken ct)
    {
        IReadOnlyList<Item> chain;
        // No entry on the folder's list is needed by a Storage admin, or by storage.archive-write inside a collection (the central archive's
        // intake): everyone else, lifecycle services included, needs Create files on the folder like any user.
        var intake = await caller.WritesForArchiveAsync(ct);
        var found = intake ? await store.ChainAsync(command.FolderId, ct) : null;
        if (intake && found is not null && StorageCaller.InCollection(found))
        {
            if (found.Any(i => i.IsDeleted)) return Result<ImportDto>.NotFound(StorageMessages.NotFound);
            chain = found;
        }
        else
        {
            var reached = await access.ReachAsync(command.FolderId, StorageRights.CreateFiles, ct);
            if (!reached.IsSuccess) return reached.As<ImportDto>();
            chain = reached.Value.Chain;
        }
        var folder = chain[^1];
        if (!folder.IsFolder) return Result<ImportDto>.Invalid(new ValidationError("Files can only be imported into a folder."));

        var data = tickets.Unprotect(command.Ticket ?? "");
        if (data is null) return Result<ImportDto>.Invalid(new ValidationError("The ticket is not valid."));
        var now = caller.Now;
        if (data.ExpiresAt <= now) return Result<ImportDto>.Invalid(new ValidationError("The ticket has expired."));
        var tenantId = tenant.Required.Id;
        if (data.ForTenant is not null && !data.ForTenant.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
            return Result<ImportDto>.Forbidden("The ticket is for another tenant.");
        if (await store.ImportOfTicketAsync(data.Id, ct) is not null)
            return Result<ImportDto>.Conflict("This ticket has been used: a ticket makes one import. Ask the source for a new one.");

        var settings = options.Value;
        if (data.Size > settings.MaxFileSize) return Result<ImportDto>.Invalid(new ValidationError($"Files can be at most {settings.MaxFileSize:N0} bytes."));
        string name;
        try { name = ItemNames.Require(string.IsNullOrWhiteSpace(command.Name) ? data.FileName : command.Name); }
        catch (DomainException e) { return Result<ImportDto>.Invalid(new ValidationError(e.Message)); }
        if (command.Conflict == NameConflict.Fail && await store.ChildByNameAsync(folder.Id, name, ct) is not null)
            return Result<ImportDto>.Conflict(StorageMessages.NameTaken(name));

        var (placement, _) = await FolderPlacements.ResolveAsync(store, settings, tenantId, chain, ct);
        var (mode, problem) = ImportPlans.Plan(data, stores, BlobLocations.Of(placement));
        if (mode is null) return Result<ImportDto>.Invalid(new ValidationError(problem!));
        if (mode == ImportMode.Link)
        {
            if (!Uri.TryCreate(data.Url, UriKind.Absolute, out var link)) return Result<ImportDto>.Invalid(new ValidationError("The ticket's link is not an address."));
            if (await fetcher.CheckAsync(link, ct) is { } refused) return Result<ImportDto>.Invalid(new ValidationError(refused));
        }

        if (placement.Limit is { } quota)
        {
            var usage = await store.UsageAsync(ct);
            if (usage.Used + usage.Pending + data.Size > quota) return Result<ImportDto>.Conflict(StorageMessages.QuotaExceeded(quota));
        }
        Guid? unit = null;
        if (gate is not null)
        {
            var reserved = await gate.ReserveUploadAsync(chain, caller.UserId, data.Size, ct);
            if (!reserved.IsSuccess) return reserved.As<ImportDto>();
            unit = reserved.Value;
        }

        ImportJob job;
        try
        {
            job = ImportJob.Start(data.Id, command.Ticket!, data.SourceTenant, data.ItemId, data.Version, name, data.ContentType, data.Size, data.Sha256,
                folder.Id, command.Conflict, unit, caller.UserId, now);
            store.Add(job);
            await store.SaveAsync(ct);
        }
        catch
        {
            if (gate is not null) await gate.ReleaseUploadAsync(unit, caller.UserId, data.Size, CancellationToken.None);
            throw;
        }
        work.Notify(tenantId);
        return ImportDto.From(job);
    }
}

/// <summary>One import (the requester's own, or any for a Storage admin or lifecycle caller).</summary>
public sealed record GetImportQuery(Guid Id) : IQuery<Result<ImportDto>>;

public sealed class GetImportHandler(IStorageStore store, StorageCaller caller) : IQueryHandler<GetImportQuery, Result<ImportDto>>
{
    public async ValueTask<Result<ImportDto>> Handle(GetImportQuery query, CancellationToken ct)
    {
        var job = await store.ImportAsync(query.Id, ct);
        if (job is null || job.RequestedBy != caller.UserId && !await caller.ManagesLifecycleAsync(ct)) return Result<ImportDto>.NotFound("The import does not exist.");
        return ImportDto.From(job);
    }
}

/// <summary>The latest imports (the caller's own, or all for a Storage admin or lifecycle caller), newest first.</summary>
public sealed record ListImportsQuery(int Take = 50) : IQuery<Result<IReadOnlyList<ImportDto>>>;

public sealed class ListImportsHandler(IStorageStore store, StorageCaller caller) : IQueryHandler<ListImportsQuery, Result<IReadOnlyList<ImportDto>>>
{
    public async ValueTask<Result<IReadOnlyList<ImportDto>>> Handle(ListImportsQuery query, CancellationToken ct)
    {
        var all = await caller.ManagesLifecycleAsync(ct);
        var me = caller.UserId;
        var jobs = await store.ImportsAsync(Math.Clamp(query.Take, 1, 200), ct);
        return jobs.Where(j => all || j.RequestedBy == me).Select(ImportDto.From).ToList();
    }
}

/// <summary>
/// The processor's import step: takes the current tenant's pending imports (and running ones whose replica died), copies each one's
/// bytes (see <see cref="ImportMode"/>), checks size and SHA-256 against the ticket, and only then makes the file in the folder (or a new
/// version of the file of that name, with Replace). A mismatch deletes the copy and fails the job for good; a store that is down
/// sends it back for another round, up to <see cref="ImportJob.MaxAttempts"/>. The quota reserved at the start is committed with the file
/// and released when the job fails.
/// </summary>
public sealed class ImportRunner(IStorageStore store, IBlobStores stores, IExportTickets tickets, ITicketFetcher fetcher, IFileScanner scanner, IStorageWork work,
    ITenantContext tenant, IOptions<StorageOptions> options, TimeProvider clock, ILoggerFactory loggers, QuotaGate? quota = null)
{
    /// <summary>The size of the parts a streamed copy writes (S3 needs at least 5 MiB for all but the last).</summary>
    internal const int PartSize = 8 * 1024 * 1024;

    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.ImportRunner");

    /// <returns>How many imports ended (completed or failed) in this round.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var settings = options.Value.Exchange;
        if (settings.ImportBatch <= 0) return 0;
        var ended = 0;
        foreach (var job in await store.ImportsToRunAsync(clock.GetUtcNow() - settings.ImportStale, settings.ImportBatch, ct))
        {
            job.Began(clock.GetUtcNow());
            await store.SaveAsync(ct); // the claim: a replica that claimed it first wins, the other's save fails and its round ends
            if (await RunOneAsync(job, ct)) ended++;
        }
        return ended;
    }

    private async Task<bool> RunOneAsync(ImportJob job, CancellationToken ct)
    {
        var tenantId = tenant.Required.Id;
        string? key = null;
        string location = "";
        try
        {
            var data = tickets.Unprotect(job.Ticket ?? "");
            if (data is null) return await FailAsync(job, "The ticket cannot be read any more.", null, "", ct);

            var chain = await store.ChainAsync(job.FolderId, ct);
            if (chain is null || chain.Any(i => i.IsDeleted)) return await FailAsync(job, "The target folder is gone.", null, "", ct);
            var folder = chain[^1];

            var (placement, placementId) = await FolderPlacements.ResolveAsync(store, options.Value, tenantId, chain, ct);
            location = BlobLocations.Of(placement);
            var (mode, problem) = ImportPlans.Plan(data, stores, location);
            if (mode is null) return await FailAsync(job, problem!, null, location, ct);

            var now = clock.GetUtcNow();
            key = Blob.NewKey(tenantId, now);
            var target = stores.Get(location);
            var copied = await CopyAsync(data, mode.Value, target, key, ct);
            if (copied.Length != data.Size) return await FailAsync(job, $"The copy is {copied.Length} bytes, the ticket says {data.Size}.", key, location, ct);
            if (!copied.Sha256.Equals(data.Sha256, StringComparison.OrdinalIgnoreCase))
                return await FailAsync(job, $"The checksum of the bytes ({copied.Sha256[..12]}…) is not the ticket's ({data.Sha256[..12]}…).", key, location, ct);

            now = clock.GetUtcNow();
            var scan = scanner.Enabled ? ScanStatus.Pending : ScanStatus.Clean;
            var thumbnail = Thumbnails.Supports(data.ContentType, data.Size, options.Value);
            var version = FileVersion.Create(key, data.Size, data.ContentType, job.RequestedBy, now);
            var existing = await store.ChildByNameAsync(folder.Id, job.FileName, ct);
            Item file;
            if (existing is not null && job.Conflict == NameConflict.Replace)
            {
                if (existing.IsFolder) return await FailAsync(job, $"'{existing.Name}' is a folder; it cannot be replaced by a file.", key, location, ct);
                if (await store.WopiLockAsync(existing.Id, ct) is { } locked && !locked.IsExpired(now))
                    return await FailAsync(job, $"'{existing.Name}' is open for editing in the office editor.", key, location, ct);
                existing.AddVersion(version, job.RequestedBy, now, scan);
                file = existing;
            }
            else
            {
                var name = await FreeNames.FindAsync(store, folder.Id, job.FileName, job.Conflict == NameConflict.KeepBoth, (n, i) => ItemNames.Numbered(n, i, isFolder: false), ct);
                if (name is null) return await FailAsync(job, StorageMessages.NameTaken(job.FileName), key, location, ct);
                file = Item.CreateFile(folder, name, job.RequestedBy, version, now, scan);
                store.Add(file);
            }
            store.Add(Blob.Create(key, location, data.Size, now, scan == ScanStatus.Pending, thumbnail, copied.Sha256, placementId));
            job.Complete(file.Id, mode.Value, now);
            store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.ImportFinished, file.Id, ItemKind.File, file.Name, folder.Id, null, job.RequestedBy, now,
                $"completed: {data.Size} bytes from {data.SourceTenant} ({mode})")));
            await store.SaveAsync(ct);
            key = null; // the file owns it now
            if (quota is not null) await quota.CommitUploadAsync(job.UnitId, job.RequestedBy, job.Size, ct);
            if (scan == ScanStatus.Pending || thumbnail) work.Notify(tenantId);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (key is not null) await DiscardAsync(location, key);
            if (e is TicketLinkException) return await FailAsync(job, e.Message, null, location, ct);
            _log.LogWarning(e, "Storage: import {Import} of tenant {Tenant} failed (attempt {Attempt}).", job.Id, tenantId, job.Attempts);
            job.Retry(e.Message, clock.GetUtcNow());
            if (job.Status == ImportStatus.Failed) await EndedAsync(job, ct);
            else await store.SaveAsync(ct);
            return job.Status == ImportStatus.Failed;
        }
    }

    /// <summary>The bytes' SHA-256 and length as they are in the target after the copy.</summary>
    private async Task<(string Sha256, long Length)> CopyAsync(ExportTicketData data, ImportMode mode, IBlobStore target, string key, CancellationToken ct)
    {
        var settings = options.Value.Exchange;
        var source = BlobLocations.Parse(data.Location);
        if (mode == ImportMode.ServerSideCopy)
        {
            var from = stores.Get(data.Location);
            if (await target.CopyFromAsync(from, data.BlobKey, key, data.Size, ct))
            {
                // A size and checksum read back from the target: the copy happened inside the provider, nothing here has seen the bytes.
                var read = await BlobHashing.HashAsync(target, key, ct) ?? throw new InvalidOperationException("The copy cannot be read back.");
                if (!settings.VerifyServerSideCopies) return (data.Sha256, read.Length);
                return read;
            }
            mode = ImportMode.Streamed; // the provider cannot copy inside itself: stream
        }

        BlobContent content;
        if (mode == ImportMode.Streamed)
            content = await stores.Get(data.Location).OpenAsync(data.BlobKey, ct) ?? throw new TicketLinkException("The source bytes are missing from their store.");
        else
            content = await fetcher.OpenAsync(new Uri(data.Url!), data.Size, ct);
        await using (content.Stream)
        {
            if (content.Length != data.Size) throw new TicketLinkException($"The source is {content.Length} bytes, the ticket says {data.Size}.");
            return await StreamAsync(target, key, data.ContentType, content.Stream, data.Size, ct);
        }
    }

    /// <summary>Writes a stream to the target in parts and returns the SHA-256 and length of what was written; an unfinished upload is aborted.</summary>
    internal static async Task<(string Sha256, long Length)> StreamAsync(IBlobStore target, string key, string contentType, Stream data, long size, CancellationToken ct)
    {
        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var upload = await target.StartUploadAsync(key, contentType, ct);
        var receipts = new List<string>();
        long written = 0;
        try
        {
            if (size == 0)
            {
                await target.WritePartAsync(key, upload, 1, 0, new MemoryStream([]), 0, ct);
            }
            else
            {
                var buffer = new byte[Math.Max(PartSize, target.MinPartSize)];
                var part = 1;
                while (written < size)
                {
                    var want = (int)Math.Min(buffer.Length, size - written);
                    var read = 0;
                    while (read < want)
                    {
                        var n = await data.ReadAsync(buffer.AsMemory(read, want - read), ct);
                        if (n == 0) throw new IOException($"The source ended after {written + read} of {size} bytes.");
                        read += n;
                    }
                    hasher.AppendData(buffer, 0, read);
                    using var chunk = new MemoryStream(buffer, 0, read, writable: false);
                    var receipt = await target.WritePartAsync(key, upload, part++, written, chunk, read, ct);
                    if (receipt is not null) receipts.Add(receipt);
                    written += read;
                }
                if (await data.ReadAsync(new byte[1], ct) > 0) throw new TicketLinkException("The source is longer than the ticket says.");
            }
            await target.CompleteUploadAsync(key, upload, receipts, size, ct);
        }
        catch
        {
            try { await target.AbortUploadAsync(key, upload, CancellationToken.None); } catch { /* the provider's own leftovers sweep */ }
            throw;
        }
        return (Convert.ToHexString(hasher.GetHashAndReset()), written);
    }

    private async Task<bool> FailAsync(ImportJob job, string why, string? key, string location, CancellationToken ct)
    {
        if (key is not null) await DiscardAsync(location, key);
        var now = clock.GetUtcNow();
        job.Fail(why, now);
        await EndedAsync(job, ct);
        return true;
    }

    private async Task EndedAsync(ImportJob job, CancellationToken ct)
    {
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.ImportFinished, job.ItemId ?? Guid.Empty, ItemKind.File, job.FileName, job.FolderId, null, job.RequestedBy,
            clock.GetUtcNow(), $"failed: {job.LastError} (from {job.SourceTenant})")));
        await store.SaveAsync(ct);
        if (quota is not null) await quota.ReleaseUploadAsync(job.UnitId, job.RequestedBy, job.Size, ct);
        _log.LogWarning("Storage: import {Import} of tenant {Tenant} failed: {Error}", job.Id, tenant.Required.Id, job.LastError);
    }

    private async Task DiscardAsync(string location, string key)
    {
        try { await stores.Get(location).DeleteAsync(key, CancellationToken.None); }
        catch { /* an orphan in the store; the failure that got here is the one to report */ }
    }
}
