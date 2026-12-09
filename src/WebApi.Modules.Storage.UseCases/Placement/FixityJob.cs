using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

/// <summary>What one round of the fixity job did.</summary>
public sealed record FixityRound(int Hashed, int Verified, int Failed, long BytesRead)
{
    public int Total => Hashed + Verified + Failed;
}

/// <summary>
/// The fixity job's round for the current tenant: first the blobs in use that have no checksum yet (written before checksums, by
/// the office editor, or too big to hash when they were uploaded) are read once and given theirs; then, when
/// <see cref="FixitySettings.Interval"/> has passed since a blob was last verified, it is read back and compared with its
/// SHA-256 and its size. What does not match (changed bytes, a different length, a missing object) is marked
/// (<see cref="Blob.FixityError"/>), and a <see cref="StorageEventTypes.FixityFailed"/> event goes to the feed once per failure;
/// nothing is deleted or repaired here: the owner decides (restore from the source, take the file down). A failed blob is checked
/// again at the next interval, and a pass clears its mark. The round reads at most <see cref="FixitySettings.MaxBytesPerRound"/>.
/// </summary>
public sealed class FixityJob(IStorageStore store, IBlobStores stores, TimeProvider clock, IOptions<StorageOptions> options, ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.FixityJob");

    public async Task<FixityRound> RunAsync(CancellationToken ct)
    {
        var settings = options.Value.Fixity;
        if (settings.Interval <= TimeSpan.Zero || settings.Batch <= 0) return new FixityRound(0, 0, 0, 0);

        int hashed = 0, verified = 0, failed = 0;
        long bytes = 0;
        var now = clock.GetUtcNow();

        foreach (var blob in await store.BlobsToHashAsync(settings.Batch, ct))
        {
            if (bytes >= settings.MaxBytesPerRound) break;
            (string Sha256, long Length)? read;
            try { read = await BlobHashing.HashAsync(stores.Get(blob.Location ?? ""), blob.Id, ct); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(e, "Storage: could not read blob {Blob} to take its checksum; trying again next round.", blob.Id);
                continue;
            }
            if (read is null)
            {
                // Missing from its store: nothing to hash. It is a failure to report, not a checksum to remember.
                Fail(blob, "the bytes are missing from their store", now);
                failed++;
                continue;
            }
            bytes += read.Value.Length;
            if (read.Value.Length != blob.Size)
            {
                Fail(blob, $"the object is {read.Value.Length} bytes, the database says {blob.Size}", now);
                failed++;
                continue;
            }
            blob.Hashed(read.Value.Sha256, now);
            blob.FixityPassed(now);
            hashed++;
        }
        if (hashed + failed > 0) await store.SaveAsync(ct);

        var due = now - settings.Interval;
        foreach (var blob in await store.BlobsToVerifyAsync(due, settings.Batch, ct))
        {
            if (bytes >= settings.MaxBytesPerRound) break;
            (string Sha256, long Length)? read;
            try { read = await BlobHashing.HashAsync(stores.Get(blob.Location ?? ""), blob.Id, ct); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(e, "Storage: could not read blob {Blob} to verify it; trying again next round.", blob.Id);
                continue;
            }
            if (read is null)
            {
                Fail(blob, "the bytes are missing from their store", now);
                failed++;
                continue;
            }
            bytes += read.Value.Length;
            if (read.Value.Length != blob.Size)
            {
                Fail(blob, $"the object is {read.Value.Length} bytes, the database says {blob.Size}", now);
                failed++;
            }
            else if (!read.Value.Sha256.Equals(blob.Sha256, StringComparison.Ordinal))
            {
                Fail(blob, $"the checksum is {read.Value.Sha256[..12]}…, it was {blob.Sha256![..12]}…", now);
                failed++;
            }
            else
            {
                blob.FixityPassed(now);
                verified++;
            }
        }
        if (hashed + verified + failed > 0) await store.SaveAsync(ct);
        return new FixityRound(hashed, verified, failed, bytes);
    }

    private void Fail(Blob blob, string why, DateTimeOffset now)
    {
        var first = !blob.FixityBroken;
        blob.FixityFailed(why, now);
        _log.LogError("Storage: fixity of blob {Blob} failed: {Why}.", blob.Id, why);
        // One event per failure that starts, not one per check: the feed is for the owner to act on.
        if (first)
            store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.FixityFailed, Guid.Empty, ItemKind.File, blob.Id, null, null, "system", now, why)));
    }
}

/// <summary>Where the checksums and fixity checks stand: for the Storage admin and the archive's status page.</summary>
public sealed record FixityStatusDto(long Hashed, long Unhashed, long Broken, DateTimeOffset? OldestCheck, IReadOnlyList<BrokenBlobDto> Failures);

public sealed record BrokenBlobDto(string BlobKey, string Location, long Size, string? Sha256, string Error, DateTimeOffset? CheckedAt);

public sealed record GetFixityQuery(int Take = 50) : IQuery<Result<FixityStatusDto>>;

public sealed class GetFixityHandler(IStorageStore store, Access.StorageCaller caller) : IQueryHandler<GetFixityQuery, Result<FixityStatusDto>>
{
    public async ValueTask<Result<FixityStatusDto>> Handle(GetFixityQuery query, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct)) return Result<FixityStatusDto>.Forbidden(StorageMessages.Denied);
        var counts = await store.FixityCountsAsync(ct);
        var broken = await store.BrokenBlobsAsync(Math.Clamp(query.Take, 1, 200), ct);
        return new FixityStatusDto(counts.Hashed, counts.Unhashed, counts.Broken, counts.OldestCheck,
            [.. broken.Select(b => new BrokenBlobDto(b.Id, b.Location ?? "", b.Size, b.Sha256, b.FixityError ?? "", b.FixityCheckedAt))]);
    }
}

/// <summary>Runs a fixity round now (Storage admins and lifecycle callers) instead of waiting for the processor; returns what it did.</summary>
public sealed record RunFixityCommand : ICommand<Result<FixityRound>>;

public sealed class RunFixityHandler(FixityJob job, Access.StorageCaller caller) : ICommandHandler<RunFixityCommand, Result<FixityRound>>
{
    public async ValueTask<Result<FixityRound>> Handle(RunFixityCommand command, CancellationToken ct) =>
        await caller.ManagesLifecycleAsync(ct) ? await job.RunAsync(ct) : Result<FixityRound>.Forbidden(StorageMessages.Denied);
}
