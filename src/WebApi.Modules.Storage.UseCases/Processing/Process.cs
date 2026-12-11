using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

/// <summary>What one round of processing did for a tenant.</summary>
/// <param name="Relocating">A tenant move is running and has more to copy: the processor comes back for it at once.</param>
/// <param name="Hashed">Blobs given a checksum, <paramref name="Verified"/> blobs read back and found intact, <paramref name="FixityFailed"/> found wrong.</param>
/// <param name="Measured">Images whose pixel size was read in this round (new ones with their thumbnail, and the backfill of older ones).</param>
/// <param name="Imported">Imports that ended (completed or failed) in this round.</param>
public sealed record ProcessResult(int Scanned, int Infected, int Thumbnails, int Moved = 0, bool Relocating = false,
    int Hashed = 0, int Verified = 0, int FixityFailed = 0, int Imported = 0, int Restores = 0, bool Snapshot = false, int Measured = 0);

/// <summary>
/// The current tenant's new bytes, a batch at a time: the virus scanner reads the blobs waiting for it (their files
/// follow the verdict, and get a <c>file.scanned</c> event), then clean images get a thumbnail. Run by the processor
/// after uploads and every <see cref="StorageOptions.ProcessInterval"/>; safe to run twice. Needs no caller.
/// <para>
/// When the scanner is down, the files wait (and stay blocked). When no scanner is configured any more, files still
/// waiting are let through as clean: whoever removed the scanner chose files without scans.
/// </para>
/// </summary>
public sealed record ProcessCommand : ICommand<Result<ProcessResult>>;

public sealed class ProcessHandler(IStorageStore store, IBlobStores stores, IFileScanner scanner, IThumbnailer thumbnailer, TimeProvider clock,
    IOptions<StorageOptions> options, ILoggerFactory loggers, Holds.TierMover? mover = null, Placement.RelocationMover? relocator = null,
    Placement.FixityJob? fixity = null, Exchange.ImportRunner? importer = null, Restores.RestoreRunner? restorer = null, Costs.UsageSnapshotJob? snapshots = null,
    Images.IImageRenderer? renderer = null) : ICommandHandler<ProcessCommand, Result<ProcessResult>>
{
    public const int Batch = 20;

    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.Process");

    public async ValueTask<Result<ProcessResult>> Handle(ProcessCommand command, CancellationToken ct)
    {
        var (scanned, infected) = await ScanAsync(ct);
        var (thumbnails, measured) = await ThumbnailsAsync(ct);
        measured += await BackfillSizesAsync(ct);
        var moved = mover is null ? 0 : await mover.MoveAsync(ct);
        var relocation = relocator is null ? new Placement.RelocationRound(0, false) : await relocator.RelocateAsync(ct);
        var imported = importer is null ? 0 : await importer.RunAsync(ct);
        var round = fixity is null ? new Placement.FixityRound(0, 0, 0, 0) : await fixity.RunAsync(ct);
        var restores = restorer is null ? 0 : await restorer.RunAsync(ct);
        var snapshot = snapshots is not null && await snapshots.RunAsync(force: false, ct);
        return new ProcessResult(scanned, infected, thumbnails, moved + relocation.Moved, relocation.Active, round.Hashed, round.Verified, round.Failed, imported, restores, snapshot, measured);
    }

    private async Task<(int Scanned, int Infected)> ScanAsync(CancellationToken ct)
    {
        int scanned = 0, infected = 0;
        foreach (var blob in await store.BlobsToScanAsync(Batch, ct))
        {
            string? threat;
            if (!scanner.Enabled)
            {
                threat = null;
            }
            else
            {
                try
                {
                    var content = await stores.Get(blob.Location ?? "").OpenAsync(blob.Id, ct);
                    if (content is null)
                    {
                        threat = "content missing"; // nothing to hand out anyway; keeps it blocked and out of the queue
                    }
                    else
                    {
                        await using var stream = content.Stream;
                        threat = await scanner.ScanAsync(stream, ct);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // The scanner or the store is down: the rest would fail the same way. They wait for the next round.
                    _log.LogWarning(e, "Storage: could not scan blob {Blob}; new files stay blocked until the scanner answers.", blob.Id);
                    break;
                }
            }

            var now = clock.GetUtcNow();
            blob.Scanned(threat, now);
            foreach (var file in await store.FilesWithBlobAsync(blob.Id, ct)) file.Scanned(blob.Id, threat, now);
            await store.SaveAsync(ct);
            scanned++;
            if (threat is not null)
            {
                infected++;
                _log.LogWarning("Storage: blob {Blob} is infected ({Threat}); its files are quarantined.", blob.Id, threat);
            }
        }
        return (scanned, infected);
    }

    private async Task<(int Thumbnails, int Measured)> ThumbnailsAsync(CancellationToken ct)
    {
        int made = 0, measured = 0;
        var size = Math.Clamp(options.Value.ThumbnailSize, 32, 2048);
        foreach (var blob in await store.BlobsToThumbnailAsync(Batch, ct))
        {
            var blobStore = stores.Get(blob.Location ?? "");
            byte[]? thumbnail;
            try
            {
                var content = await blobStore.OpenAsync(blob.Id, ct);
                if (content is null) thumbnail = null;
                else
                {
                    await using var stream = content.Stream;
                    thumbnail = await thumbnailer.MakeAsync(stream, size, ct);
                }
                if (thumbnail is not null) await BlobWrites.PutAsync(blobStore, blob.ThumbnailKey, "image/webp", thumbnail, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(e, "Storage: could not make the thumbnail of blob {Blob}; trying again next round.", blob.Id);
                break;
            }
            blob.ThumbnailMade(thumbnail is not null);
            // The new image's size is kept with its thumbnail, so nobody has to open the bytes to learn it later.
            if (thumbnail is not null && await TryMeasureAsync(blob, blobStore, ct)) measured++;
            await store.SaveAsync(ct);
            if (thumbnail is not null) made++;
        }
        return (made, measured);
    }

    /// <summary>
    /// Backfill: images stored before sizes were kept at upload get theirs, a batch per round, until none is left.
    /// An image whose size cannot be read is marked like one whose thumbnail failed, so it is not tried again.
    /// </summary>
    private async Task<int> BackfillSizesAsync(CancellationToken ct)
    {
        if (renderer is null) return 0;
        var measured = 0;
        foreach (var blob in await store.BlobsToMeasureAsync(Batch, ct))
        {
            if (await TryMeasureAsync(blob, stores.Get(blob.Location ?? ""), ct)) measured++;
            else if (blob.Width is null) blob.ThumbnailMade(false);
            await store.SaveAsync(ct);
        }
        return measured;
    }

    private async Task<bool> TryMeasureAsync(Blob blob, IBlobStore blobStore, CancellationToken ct)
    {
        if (renderer is null || blob.Width is not null) return false;
        try
        {
            var content = await blobStore.OpenAsync(blob.Id, ct);
            if (content is null) return false;
            Images.ImageSize? size;
            await using (var stream = content.Stream) size = await renderer.MeasureAsync(stream, ct);
            if (size is null) return false;
            blob.Measured(size.Width, size.Height);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(e, "Storage: could not read the size of image blob {Blob}; trying again next round.", blob.Id);
            return false;
        }
    }
}
