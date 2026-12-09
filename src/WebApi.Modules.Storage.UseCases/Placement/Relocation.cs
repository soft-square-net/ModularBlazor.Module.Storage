using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

// Moving a tenant's existing files to where its placement says they belong. A platform admin starts, pauses, resumes and
// cancels the job; the processor does the work a few files at a time (see RelocationMover). Read: platform admins.

/// <summary>Where the tenant's files should be (a tier's location) and how many are elsewhere.</summary>
public sealed record MoveTargetDto(string Tier, string Location, long Blobs, long Bytes);

/// <summary>Files that are not where the placement says, by where they are now.</summary>
public sealed record MoveSourceDto(string Tier, string Location, long Blobs, long Bytes);

/// <summary>What a move would do now: nothing when <see cref="Blobs"/> is 0.</summary>
public sealed record MovePlanDto(long Blobs, long Bytes, IReadOnlyList<MoveTargetDto> Targets, IReadOnlyList<MoveSourceDto> Sources);

public sealed record MoveJobDto(Guid Id, MoveStatus Status, string? Source, bool KeepOldCopies, long Total, long TotalBytes, long Moved, long MovedBytes,
    int StalledRounds, string? LastError, DateTimeOffset StartedAt, string StartedBy, DateTimeOffset UpdatedAt, DateTimeOffset? FinishedAt)
{
    public static MoveJobDto From(MoveJob j) => new(j.Id, j.Status, j.Source, j.KeepOldCopies, j.Total, j.TotalBytes, j.Moved, j.MovedBytes,
        j.StalledRounds, j.LastError, j.StartedAt, j.StartedBy, j.UpdatedAt, j.FinishedAt);
}

/// <summary>The tenant's move: what a new one would do, and the current (or last) job.</summary>
public sealed record MoveDto(string TenantId, MovePlanDto Plan, MoveJobDto? Job);

public sealed record GetMoveQuery : IQuery<Result<MoveDto>>;

public static class MovePlans
{
    /// <summary>The tiers with a location, and where each belongs.</summary>
    public static IReadOnlyList<(StorageTier Tier, string Location)> Targets(BlobPlacement placement) =>
        Enum.GetValues<StorageTier>().Select(t => (Tier: t, Location: placement.LocationOf(t))).Where(t => t.Location is not null)
            .Select(t => (t.Tier, t.Location!)).ToList();

    public static async Task<MovePlanDto> PlanAsync(IStorageStore store, BlobPlacement placement, CancellationToken ct)
    {
        var targets = new List<MoveTargetDto>();
        var sources = new List<MoveSourceDto>();
        foreach (var (tier, location) in Targets(placement))
        {
            var outside = await store.BlobsOutsideAsync(tier, location, ct);
            if (outside.Count == 0) continue;
            targets.Add(new MoveTargetDto(tier.ToString(), location, outside.Sum(o => o.Count), outside.Sum(o => o.Bytes)));
            sources.AddRange(outside.Select(o => new MoveSourceDto(tier.ToString(), o.Location, o.Count, o.Bytes)));
        }
        return new MovePlanDto(targets.Sum(t => t.Blobs), targets.Sum(t => t.Bytes), targets, sources);
    }
}

public sealed class GetMoveHandler(IStorageStore store, ITenantContext tenant, IOptions<StorageOptions> options)
    : IQueryHandler<GetMoveQuery, Result<MoveDto>>
{
    public async ValueTask<Result<MoveDto>> Handle(GetMoveQuery query, CancellationToken ct)
    {
        var placement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        var plan = await MovePlans.PlanAsync(store, placement, ct);
        var job = await store.LatestMoveJobAsync(ct);
        return new MoveDto(tenant.Required.Id, plan, job is null ? null : MoveJobDto.From(job));
    }
}

/// <summary>
/// Starts moving the tenant's existing files to where its placement says (each file to the location of its tier).
/// <paramref name="Source"/> limits the move to the files in one location ("" is the module's disk). One move at a time.
/// The old copies are deleted once the new one is verified, unless <paramref name="KeepOldCopies"/>.
/// </summary>
public sealed record StartMoveCommand(string? Source, bool KeepOldCopies) : ICommand<Result<MoveDto>>;

public sealed class StartMoveHandler(IStorageStore store, ITenantContext tenant, IOptions<StorageOptions> options, BucketAudit audit, TimeProvider clock,
    IStorageWork work, ISender sender) : ICommandHandler<StartMoveCommand, Result<MoveDto>>
{
    public async ValueTask<Result<MoveDto>> Handle(StartMoveCommand command, CancellationToken ct)
    {
        if (await store.ActiveMoveJobAsync(ct) is not null)
            return Result<MoveDto>.Conflict("A move of this tenant's files is already under way: pause, resume or cancel it first.");
        var placement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        var plan = await MovePlans.PlanAsync(store, placement, ct);
        var source = command.Source?.Trim();
        var (blobs, bytes) = source is null
            ? (plan.Blobs, plan.Bytes)
            : (plan.Sources.Where(s => s.Location == source).Sum(s => s.Blobs), plan.Sources.Where(s => s.Location == source).Sum(s => s.Bytes));
        if (blobs == 0)
            return Result<MoveDto>.Invalid(new ValidationError(source is null
                ? "Every file is already where the placement says: there is nothing to move."
                : $"No file waits in '{(source.Length == 0 ? BlobLocations.LocalDisk : source)}': there is nothing to move from there."));

        var now = clock.GetUtcNow();
        MoveJob job;
        try { job = MoveJob.Start(source, command.KeepOldCopies, blobs, bytes, audit.Actor, now); }
        catch (DomainException e) { return Result<MoveDto>.Invalid(new ValidationError(e.Message)); }
        store.Add(job);
        var detail = $"{blobs} files, {bytes} bytes" + (source is null ? "" : $" from {Describe(source)}");
        store.Add(MoveEvents.For(StorageEventTypes.MoveStarted, audit.Actor, now, detail));
        await store.SaveAsync(ct);
        audit.Done($"started moving the files of tenant {tenant.Required.Id} ({detail})", "", "");
        work.Notify(tenant.Required.Id);
        return await sender.Send(new GetMoveQuery(), ct);
    }

    internal static string Describe(string location) => location.Length == 0 ? BlobLocations.LocalDisk : location;
}

public enum MoveControl { Pause, Resume, Cancel }

/// <summary>Pauses a running move, resumes a paused or failed one, or cancels one that has not ended. Copied files stay copied.</summary>
public sealed record ControlMoveCommand(MoveControl Action) : ICommand<Result<MoveDto>>;

public sealed class ControlMoveHandler(IStorageStore store, ITenantContext tenant, BucketAudit audit, TimeProvider clock, IStorageWork work, ISender sender)
    : ICommandHandler<ControlMoveCommand, Result<MoveDto>>
{
    public async ValueTask<Result<MoveDto>> Handle(ControlMoveCommand command, CancellationToken ct)
    {
        var job = await store.ActiveMoveJobAsync(ct);
        if (job is null) return Result<MoveDto>.NotFound("There is no move to " + command.Action.ToString().ToLowerInvariant() + ".");
        var now = clock.GetUtcNow();
        try
        {
            switch (command.Action)
            {
                case MoveControl.Pause: job.Pause(now); break;
                case MoveControl.Resume: job.Resume(now); break;
                default: job.Cancel(now); break;
            }
        }
        catch (DomainException e)
        {
            return Result<MoveDto>.Conflict(e.Message);
        }
        var word = command.Action switch { MoveControl.Pause => "paused", MoveControl.Resume => "resumed", _ => "cancelled" };
        var detail = $"{word}: {job.Moved}/{job.Total} files";
        store.Add(MoveEvents.For(StorageEventTypes.MoveChanged, audit.Actor, now, detail));
        await store.SaveAsync(ct);
        audit.Done($"{word} the move of the files of tenant {tenant.Required.Id} ({job.Moved}/{job.Total} files)", "", "");
        if (job.Status == MoveStatus.Running) work.Notify(tenant.Required.Id);
        return await sender.Send(new GetMoveQuery(), ct);
    }
}

internal static class MoveEvents
{
    /// <summary>A feed entry about the move (not about an item): the audit of who did what to where the files are.</summary>
    public static StorageEvent For(string type, string by, DateTimeOffset at, string detail) =>
        StorageEvent.From(new ItemEvent(type, Guid.Empty, ItemKind.Folder, "move", null, null, by, at, detail));
}

/// <summary>What a round of the mover did.</summary>
public sealed record RelocationRound(int Moved, bool Active);

/// <summary>
/// The processor's move step: for the tenant's running <see cref="MoveJob"/>, copies a few blobs (and their thumbnails)
/// to the location of their tier, verifies the copy (size and SHA-256 read back from the new place), switches the blob
/// there, and only then deletes the old copy (unless the job keeps old copies). The old copy serves readers until the
/// switch is saved, so nothing is unavailable during the move. The target is looked up every round, so a placement
/// changed meanwhile is followed; a blob that cannot be copied is tried again next round, and a job whose rounds copy
/// nothing three times in a row is marked failed (resume tries again). Safe on two replicas: the blob's move counter
/// lets one switch win.
/// </summary>
public sealed class RelocationMover(IStorageStore store, IBlobStores stores, ITenantContext tenant, IOptions<StorageOptions> options, TimeProvider clock,
    ILoggerFactory loggers)
{
    public const int Batch = 10;
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.RelocationMover");

    public async Task<RelocationRound> RelocateAsync(CancellationToken ct)
    {
        var job = await store.ActiveMoveJobAsync(ct);
        if (job is not { Status: MoveStatus.Running }) return new RelocationRound(0, false);

        var placement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        var wanted = new List<(Blob Blob, string Location)>();
        foreach (var (tier, location) in MovePlans.Targets(placement))
        {
            if (wanted.Count >= Batch) break;
            foreach (var blob in await store.BlobsToRelocateAsync(tier, location, job.Source, Batch - wanted.Count, ct)) wanted.Add((blob, location));
        }

        var now = clock.GetUtcNow();
        if (wanted.Count == 0)
        {
            job.Complete(now);
            store.Add(MoveEvents.For(StorageEventTypes.MoveFinished, "system", now, $"completed: {job.Moved}/{job.Total} files, {job.MovedBytes} bytes"));
            await store.SaveAsync(ct);
            _log.LogInformation("Storage: the move of the files of tenant {Tenant} is complete ({Moved} files).", tenant.Required.Id, job.Moved);
            return new RelocationRound(0, false);
        }

        int moved = 0;
        long bytes = 0;
        string? error = null;
        foreach (var (blob, target) in wanted)
        {
            var source = blob.Location ?? "";
            try
            {
                await CopyVerifiedAsync(blob, source, target, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                error = $"{blob.Id}: {e.Message}";
                _log.LogWarning(e, "Storage: could not move blob {Blob} to '{Target}'; trying again next round.", blob.Id, target);
                continue;
            }
            blob.MovedTo(target, blob.Tier, clock.GetUtcNow());
            await store.SaveAsync(ct); // the switch: from here readers use the new copy
            moved++;
            bytes += blob.Size;
            if (job.KeepOldCopies) continue;
            try
            {
                var from = stores.Get(source);
                await from.DeleteAsync(blob.Id, ct);
                if (blob.Thumbnail == ThumbnailState.Ready) await from.DeleteAsync(blob.ThumbnailKey, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(e, "Storage: blob {Blob} moved, but its old copy in '{Location}' could not be deleted.", blob.Id, source);
            }
        }

        now = clock.GetUtcNow();
        if (moved > 0) job.Progressed(moved, bytes, now);
        else job.Stalled(error ?? "nothing could be copied", now);
        if (job.Status == MoveStatus.Failed)
        {
            store.Add(MoveEvents.For(StorageEventTypes.MoveFinished, "system", now, $"failed: {job.LastError}; {job.Moved}/{job.Total} files"));
            _log.LogError("Storage: the move of the files of tenant {Tenant} failed after {Rounds} rounds without progress: {Error}", tenant.Required.Id, job.StalledRounds, job.LastError);
        }
        await store.SaveAsync(ct);
        return new RelocationRound(moved, job.Status == MoveStatus.Running);
    }

    /// <summary>Copies the bytes (and the thumbnail) to <paramref name="target"/> and reads them back: size and SHA-256 must match the source's.</summary>
    private async Task CopyVerifiedAsync(Blob blob, string source, string target, CancellationToken ct)
    {
        var from = stores.Get(source);
        var to = stores.Get(target);
        var sourceHash = await CopyAsync(from, to, blob.Id, "application/octet-stream", blob.Size, ct);
        var copy = await to.OpenAsync(blob.Id, ct) ?? throw new InvalidOperationException("The copy cannot be read back.");
        string copyHash;
        await using (var stream = copy.Stream)
        {
            if (copy.Length != blob.Size) throw new InvalidOperationException($"The copy is {copy.Length} bytes, the original {blob.Size}.");
            copyHash = await HashAsync(stream, ct);
        }
        if (copyHash != sourceHash) throw new InvalidOperationException("The copy's checksum differs from the original's.");
        if (blob.Thumbnail == ThumbnailState.Ready) await CopyAsync(from, to, blob.ThumbnailKey, "image/webp", null, ct);
    }

    /// <returns>The SHA-256 of what was read from the source (hex).</returns>
    private static async Task<string> CopyAsync(IBlobStore from, IBlobStore to, string key, string contentType, long? expected, CancellationToken ct)
    {
        var content = await from.OpenAsync(key, ct) ?? throw new InvalidOperationException($"The bytes of '{key}' are missing from their store.");
        await using var stream = content.Stream;
        if (expected is { } size && content.Length != size) throw new InvalidOperationException($"The original is {content.Length} bytes, the database says {size}.");
        using var hasher = new HashingReadStream(stream);
        await BlobWrites.PutAsync(to, key, contentType, hasher, content.Length, ct);
        return hasher.Hash();
    }

    private static async Task<string> HashAsync(Stream stream, CancellationToken ct) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));

    /// <summary>Hashes what passes through while a store reads it (a sequential read, so no seeking).</summary>
    private sealed class HashingReadStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public string Hash() => Convert.ToHexString(_hash.GetHashAndReset());

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            if (n > 0) _hash.AppendData(buffer, offset, n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            if (n > 0) _hash.AppendData(buffer.Span[..n]);
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _hash.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
