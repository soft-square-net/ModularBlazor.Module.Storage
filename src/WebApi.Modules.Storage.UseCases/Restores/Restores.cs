using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Costs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Events;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Restores;

/// <summary>A restore request as callers see it; <see cref="EstimatedCost"/> is from the price table (a placeholder unless the tenant entered its own).</summary>
public sealed record RestoreDto(Guid Id, Guid ItemId, int Version, string? FileName, RestoreStatus Status, RestoreSpeed Speed, int Days, long Size, string RequestedBy,
    DateTimeOffset RequestedAt, DateTimeOffset? StartedAt, DateTimeOffset? ReadyAt, DateTimeOffset? AvailableUntil, string? Reason, string? Detail,
    decimal? EstimatedCost, string? Currency, bool EstimateIsPlaceholder)
{
    public static RestoreDto From(RestoreRequest r, string? fileName, PriceBook.Row? price = null) => new(r.Id, r.ItemId, r.Version, fileName, r.Status, r.Speed, r.Days, r.Size,
        r.RequestedBy, r.RequestedAt, r.StartedAt, r.ReadyAt, r.AvailableUntil, r.Reason, r.Detail,
        price is null ? null : CostCalculator.EstimateRestore(r.Size, r.Speed, price.Prices), price?.Currency, price?.IsPlaceholder ?? false);
}

/// <summary>
/// Asks for a Deep-tier file version to be restored: whoever may read the file. The processor passes it to the provider, polls it, and
/// when the temporary copy exists sets the request ready for <c>Days</c> days and announces <c>storage.restore-ready.v1</c>. A
/// request of the same requester for the same bytes that is not ended is returned instead of a second one; the provider is asked once
/// for the bytes whoever asks. A file whose bytes are readable at once (a Deep tier that is a plain placement) needs none.
/// </summary>
public sealed record RequestRestoreCommand(Guid ItemId, int? Version, RestoreSpeed? Speed, int? Days, string? Reason) : ICommand<Result<RestoreDto>>;

public sealed class RequestRestoreHandler(ItemAccess access, IStorageStore store, IBlobStores stores, StorageCaller caller, IOptions<StorageOptions> options,
    FolderScopes scopes, PriceBook prices, IStorageWork work, ITenantContext tenant) : ICommandHandler<RequestRestoreCommand, Result<RestoreDto>>
{
    public async ValueTask<Result<RestoreDto>> Handle(RequestRestoreCommand command, CancellationToken ct)
    {
        // storage.archive-write: a file inside a collection is restored without an entry on its list (the central archive); nothing else is.
        var chain = await caller.WritesForArchiveAsync(ct) ? await store.ChainAsync(command.ItemId, ct) : null;
        var reached = chain is not null && StorageCaller.InCollection(chain)
            ? await FileVersions.ReachAsManagerAsync(store, command.ItemId, command.Version, ct)
            : await FileVersions.ReachAsync(access, command.ItemId, command.Version, ct);
        if (!reached.IsSuccess) return reached.As<RestoreDto>();
        var (item, version) = reached.Value;
        var safe = await FileVersions.SafeAsync(store, item, version, ct, withRestore: false);
        if (!safe.IsSuccess) return safe.As<RestoreDto>();
        var blob = (await store.BlobsAsync([version.BlobKey], ct)).FirstOrDefault();
        if (blob is null) return Result<RestoreDto>.NotFound("The file's content is missing from storage.");
        if (blob.Tier != StorageTier.Deep) return Result<RestoreDto>.Conflict($"'{item.Name}' is not in the Deep tier: there is nothing to restore.");
        if (!blob.RestoreRequired) return Result<RestoreDto>.Conflict($"'{item.Name}' is in the Deep tier but can be read at once: no restore is needed.");

        var settings = options.Value.Restore;
        var speed = command.Speed ?? settings.DefaultSpeed;
        if (speed == RestoreSpeed.Expedited && !settings.AllowExpedited) return Result<RestoreDto>.Invalid(new ValidationError("Expedited restores are not allowed here."));
        var days = command.Days ?? settings.DefaultDays;
        if (days < 1 || days > Math.Max(1, settings.MaxDays)) return Result<RestoreDto>.Invalid(new ValidationError($"A restored copy stays between 1 and {Math.Max(1, settings.MaxDays)} days."));

        var by = caller.UserId;
        var now = caller.Now;
        var active = await store.ActiveRestoresOfBlobAsync(blob.Id, ct);
        if (active.FirstOrDefault(r => r.RequestedBy == by) is { } mine) return RestoreDto.From(mine, item.Name, await PriceOfAsync(blob, ct));

        var folders = await scopes.LoadAsync(ct);
        var unit = await folders.UnitOfAsync(item.ParentId, ct);
        var collection = folders.CollectionOf(item.ParentId);
        var provider = stores.ProviderOf(BlobLocations.Parse(blob.Location ?? "").Connection);
        RestoreRequest request;
        try { request = RestoreRequest.Create(item.Id, version.Number, blob.Id, blob.Size, speed, days, provider, unit, collection, by, command.Reason, now); }
        catch (DomainException e) { return Result<RestoreDto>.Invalid(new ValidationError(e.Message)); }
        // Somebody else's restore of these bytes is under way or ready: this request shares it (the provider is not asked again).
        if (active.FirstOrDefault(r => r.Status == RestoreStatus.Ready && r.IsReadable(now)) is { AvailableUntil: { } until }) request.BecameReady(now, until);
        store.Add(request);
        item.Noted(StorageEventTypes.RestoreRequested, by, now, $"{request.Id:D}|{by}|v{version.Number} {speed} {days}d");
        await store.SaveAsync(ct);
        work.Notify(tenant.Required.Id);
        return RestoreDto.From(request, item.Name, await PriceOfAsync(blob, ct));
    }

    private async Task<PriceBook.Row?> PriceOfAsync(Blob blob, CancellationToken ct) =>
        (await prices.LoadAsync(ct)).FirstOrDefault(r => r.Provider == stores.ProviderOf(BlobLocations.Parse(blob.Location ?? "").Connection) && r.Tier == StorageTier.Deep);
}

/// <summary>Restore requests: the caller's own; with <paramref name="All"/> (<c>storage.lifecycle</c> or a Storage admin) everybody's.</summary>
public sealed record GetRestoresQuery(bool All, bool ActiveOnly) : IQuery<Result<IReadOnlyList<RestoreDto>>>;

public sealed class GetRestoresHandler(IStorageStore store, StorageCaller caller, PriceBook prices) : IQueryHandler<GetRestoresQuery, Result<IReadOnlyList<RestoreDto>>>
{
    public const int Take = 200;

    public async ValueTask<Result<IReadOnlyList<RestoreDto>>> Handle(GetRestoresQuery query, CancellationToken ct)
    {
        if (query.All && !await caller.ManagesLifecycleAsync(ct)) return Result<IReadOnlyList<RestoreDto>>.Forbidden(StorageMessages.Denied);
        var requests = await store.RestoresAsync(query.All ? null : caller.UserId, query.ActiveOnly, Take, ct);
        var names = (await store.ItemsAsync([.. requests.Select(r => r.ItemId).Distinct()], ct)).ToDictionary(i => i.Id, i => i.Name);
        var book = (await prices.LoadAsync(ct)).ToDictionary(r => (r.Provider, r.Tier));
        return Result<IReadOnlyList<RestoreDto>>.Success([.. requests.Select(r => RestoreDto.From(r, names.GetValueOrDefault(r.ItemId), book.GetValueOrDefault((r.Provider, StorageTier.Deep))))]);
    }
}

/// <summary>Withdraws a restore that is not ready yet: its requester, or a lifecycle manager. The provider's own restore, once asked for, runs on.</summary>
public sealed record CancelRestoreCommand(Guid Id) : ICommand<Result>;

public sealed class CancelRestoreHandler(IStorageStore store, StorageCaller caller) : ICommandHandler<CancelRestoreCommand, Result>
{
    public async ValueTask<Result> Handle(CancelRestoreCommand command, CancellationToken ct)
    {
        var request = await store.RestoreAsync(command.Id, ct);
        if (request is null || request.RequestedBy != caller.UserId && !await caller.ManagesLifecycleAsync(ct)) return Result.NotFound("There is no such restore request.");
        try { request.Cancel(caller.Now); }
        catch (DomainException e) { return Result.Conflict(e.Message); }
        await store.SaveAsync(ct);
        return Result.Success();
    }
}

/// <summary>
/// The processor's restore step. For the blobs with requests to look at: ends the ready ones whose copy expired; for those not ready
/// asks the provider (once per blob, the longest days and the fastest speed asked) and polls it every
/// <see cref="RestoreSettings.PollInterval"/>; when the copy is there the requests are ready and their requesters are told once
/// (a <c>file.restore-ready</c> event, published as <c>storage.restore-ready.v1</c>). A provider that cannot be reached is tried again
/// next round; one that has not accepted a request after two days fails it.
/// </summary>
public sealed class RestoreRunner(IStorageStore store, IBlobStores stores, IOptions<StorageOptions> options, TimeProvider clock, ILoggerFactory loggers)
{
    private static readonly TimeSpan GiveUp = TimeSpan.FromDays(2);
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.RestoreRunner");

    /// <returns>How many requests changed.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var settings = options.Value.Restore;
        var now = clock.GetUtcNow();
        var changed = 0;
        foreach (var group in (await store.RestoresDueAsync(now, now - settings.PollInterval, Math.Max(1, settings.Batch), ct)).GroupBy(r => r.BlobKey))
        {
            foreach (var r in group.Where(r => r.Status == RestoreStatus.Ready && r.AvailableUntil is { } until && until <= now)) { r.Expire(now); changed++; }

            var waiting = group.Where(r => r.Status is RestoreStatus.Requested or RestoreStatus.InProgress).ToList();
            if (waiting.Count > 0) changed += await WaitingAsync(group.Key, waiting, now, ct);

            foreach (var r in group.Where(r => r is { Status: RestoreStatus.Ready, NotifiedAt: null }))
            {
                foreach (var file in await store.FilesWithBlobAsync(r.BlobKey, ct))
                    if (file.Id == r.ItemId) file.Noted(StorageEventTypes.RestoreReady, r.RequestedBy, now, StorageRestoreReady.Detail(r.Id, r.RequestedBy, r.AvailableUntil ?? now));
                r.Notified(now);
                changed++;
            }
            await store.SaveAsync(ct);
        }
        return changed;
    }

    private async Task<int> WaitingAsync(string blobKey, List<RestoreRequest> waiting, DateTimeOffset now, CancellationToken ct)
    {
        var changed = 0;
        var blob = (await store.BlobsAsync([blobKey], ct)).FirstOrDefault();
        if (blob is null || blob.References == 0)
        {
            foreach (var r in waiting) { r.Fail("The bytes are gone.", now); changed++; }
            return changed;
        }
        try
        {
            var blobStore = stores.Get(blob.Location ?? "");
            var state = await blobStore.GetRestoreAsync(blobKey, ct);
            if (state.State == ObjectRestoreState.Archived && waiting.Any(r => r.Status == RestoreStatus.Requested))
            {
                // The most days and the fastest speed anybody asked for (Bulk < Standard < Expedited).
                await blobStore.RequestRestoreAsync(blobKey, waiting.Max(r => r.Days), waiting.Max(r => r.Speed), ct);
                state = await blobStore.GetRestoreAsync(blobKey, ct);
            }
            foreach (var r in waiting)
            {
                switch (state.State)
                {
                    case ObjectRestoreState.Missing:
                        r.Fail("The bytes are missing from their store.", now);
                        changed++;
                        break;
                    case ObjectRestoreState.NotArchived:
                        // Readable at once (a provider without archive classes, or an object the provider already made readable).
                        r.BecameReady(now, now.AddDays(r.Days));
                        changed++;
                        break;
                    case ObjectRestoreState.Restored:
                        r.BecameReady(now, state.Until ?? now.AddDays(r.Days));
                        changed++;
                        break;
                    default: // Archived (just asked for) or InProgress
                        if (r.Status == RestoreStatus.Requested) { r.Started(now); changed++; }
                        else r.Checked(now);
                        break;
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "Storage: could not ask the provider about the restore of blob {Blob}; trying again next round.", blobKey);
            foreach (var r in waiting)
            {
                if (r.Status == RestoreStatus.Requested && now - r.RequestedAt > GiveUp) { r.Fail("The provider did not accept the request.", now); changed++; }
                else r.Checked(now);
            }
        }
        return changed;
    }
}
