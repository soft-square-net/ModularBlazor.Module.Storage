using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Items;

/// <summary>What one sweep of a tenant did.</summary>
public sealed record SweepResult(int ItemsPurged, int BlobsDeleted, long BytesFreed, int UploadsExpired, int EventsRemoved = 0, int RenditionsDeleted = 0,
    int VersionsPruned = 0);

/// <summary>
/// The current tenant's housekeeping, run by the sweeper every <see cref="StorageOptions.SweepInterval"/> (and by Storage
/// admins on demand): items in the recycle bin longer than <see cref="StorageOptions.RecycleBinDays"/> are purged,
/// unfinished uploads past their lifetime are aborted, blobs nobody uses any more are deleted from their stores, image
/// renditions of an old version (new bytes, a new focal point, a file gone) are deleted, and events
/// older than <see cref="StorageOptions.EventRetentionDays"/> leave the feed. With a version retention
/// (<see cref="BlobPlacement.KeepVersions"/>, <see cref="BlobPlacement.KeepVersionDays"/>), earlier versions beyond it are
/// pruned first; versions on hold are kept.
/// It works in batches, so a big backlog takes a few sweeps. Needs no caller.
/// </summary>
public sealed record SweepCommand : ICommand<Result<SweepResult>>;

public sealed class SweepHandler(IStorageStore store, IBlobStores stores, Purger purger, RenditionSweeper renditions, TimeProvider clock, IOptions<StorageOptions> options,
    ILoggerFactory loggers, VersionPruner? pruner = null, QuotaGate? quota = null, QuotaReconciler? reconciler = null, IQuotaStore? quotas = null)
    : ICommandHandler<SweepCommand, Result<SweepResult>>
{
    private const int MaxBatches = 10;
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.Sweep");

    public async ValueTask<Result<SweepResult>> Handle(SweepCommand command, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var purged = 0;
        if (options.Value.RecycleBinDays > 0)
        {
            var before = now.AddDays(-options.Value.RecycleBinDays);
            for (var batch = 0; batch < MaxBatches; batch++)
            {
                var expired = await store.DeletedBeforeAsync(before, Purger.Batch, ct);
                foreach (var item in expired)
                {
                    // An earlier purge in this batch may have taken it (it was below a purged folder).
                    if (await store.ChainAsync(item.Id, ct) is null) continue;
                    purged += await purger.PurgeAsync(item, "system", ct);
                }
                if (expired.Count < Purger.Batch) break;
            }
        }

        var uploads = 0;
        var expiredUploads = await store.ExpiredUploadsAsync(now, Purger.Batch, ct);
        foreach (var upload in expiredUploads)
        {
            try
            {
                await stores.Get(upload.Location ?? "").AbortUploadAsync(upload.BlobKey, upload.ProviderUploadId, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogWarning(e, "Storage: could not abort the expired upload {Upload} in its store; forgetting it anyway.", upload.Id);
            }
            store.Remove(upload);
            uploads++;
        }
        if (uploads > 0)
        {
            await store.SaveAsync(ct);
            if (quota is not null)
                foreach (var upload in expiredUploads) await quota.ReleaseUploadAsync(upload.UnitId, upload.CreatedBy, upload.Size, ct);
        }

        var pruned = pruner is null ? 0 : await pruner.PruneAsync(ct, MaxBatches);
        var (blobs, bytes) = await purger.DeleteUnusedBlobsAsync(ct, MaxBatches);
        var renditionsDeleted = await renditions.SweepAsync(ct, MaxBatches);
        // The counters are recounted now and then, report only (an admin corrects them; see QuotaSettings.AutoCorrect). Not with an
        // org tree: a background run has no caller to read it for, and without it units and primary units are unknown.
        if (reconciler is not null && quotas is not null && options.Value.Quotas.ReconcileInterval > TimeSpan.Zero
            && string.IsNullOrWhiteSpace(options.Value.Quotas.OrganizationApiBaseUrl)
            && (await quotas.LatestRunAsync(false, ct) is not { } last || now - last.At >= options.Value.Quotas.ReconcileInterval))
            await reconciler.RunAsync(options.Value.Quotas.AutoCorrect, "system", ct);
        var events = options.Value.EventRetentionDays > 0
            ? await store.DeleteEventsBeforeAsync(now.AddDays(-options.Value.EventRetentionDays), ct)
            : 0;
        return new SweepResult(purged, blobs, bytes, uploads, events, renditionsDeleted, pruned);
    }
}

/// <summary>
/// The version retention of the current tenant (<see cref="BlobPlacement.KeepVersions"/>,
/// <see cref="BlobPlacement.KeepVersionDays"/>): removes earlier versions beyond it, never the current one and never
/// one on hold (see <see cref="Item.PruneVersions"/>). Their blobs lose a reference; the sweep then deletes unused bytes.
/// </summary>
public sealed class VersionPruner(IStorageStore store, soft.square.net.WebApi.Contracts.Tenancy.ITenantContext tenant, TimeProvider clock,
    IOptions<StorageOptions> options, QuotaGate? quota = null)
{
    public const int Batch = 100;

    /// <returns>How many versions were removed.</returns>
    public async Task<int> PruneAsync(CancellationToken ct, int maxBatches = 1)
    {
        var placement = await store.PlacementAsync(options.Value, tenant.Required.Id, ct);
        if (!placement.PrunesVersions) return 0;
        var now = clock.GetUtcNow();
        var keep = placement.KeepVersions is > 0 and var n ? n : 0;
        DateTimeOffset? replacedBefore = placement.KeepVersionDays is > 0 and var days ? now.AddDays(-days) : null;
        var removed = 0;
        var seen = new HashSet<Guid>();
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var files = await store.FilesWithEarlierVersionsAsync(seen, keep > 0 ? keep + 1 : 2, replacedBefore, Batch, ct);
            if (files.Count == 0) break;
            var holds = (await store.HoldsOfAsync(files.Select(f => f.Id).ToArray(), ct)).ToLookup(h => h.ItemId);
            var released = new List<string>();
            foreach (var file in files)
            {
                var held = holds[file.Id].ToList();
                var gone = file.PruneVersions(keep, replacedBefore, number => held.Any(h => h.Keeps(number)), now);
                released.AddRange(gone.Select(v => v.BlobKey));
                removed += gone.Count;
                if (quota is not null && gone.Count > 0) await quota.GiveBackVersionsAsync(file, gone, ct);
            }
            var blobs = (await store.BlobsAsync(released.Distinct().ToArray(), ct)).ToDictionary(b => b.Id);
            foreach (var key in released)
                if (blobs.TryGetValue(key, out var blob)) blob.Release();
            await store.SaveAsync(ct);
            seen.UnionWith(files.Select(f => f.Id)); // done: what still matches keeps versions on hold or not yet due
            if (files.Count < Batch) break;
        }
        return removed;
    }
}
