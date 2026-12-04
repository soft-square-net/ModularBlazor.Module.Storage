using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Events;

/// <summary>One event of the feed. <see cref="Type"/> is one of <see cref="StorageEventTypes"/>.</summary>
public sealed record StorageEventDto(long Id, string Type, Guid ItemId, ItemKind Kind, string Name, Guid? ParentId, int? FileVersion,
    string By, DateTimeOffset At, string? Detail)
{
    public static StorageEventDto From(StorageEvent e) => new(e.Id, e.Type, e.ItemId, e.Kind, e.Name, e.ParentId, e.FileVersion, e.By, e.At, e.Detail);
}

/// <summary>A page of the feed: read the next one with <c>after = Last</c> (the same value again when there was nothing new).</summary>
public sealed record EventPage(IReadOnlyList<StorageEventDto> Events, long Last, bool More);

/// <summary>
/// The tenant's events after <see cref="After"/>, oldest first: what workflows (Elsa) poll to react to files. A reader
/// keeps the last id it handled. Events are kept for <c>Storage:EventRetentionDays</c>; the newest seconds
/// (<c>Storage:EventDelay</c>) are held back, so a slower save cannot land behind an id a reader already passed.
/// </summary>
public sealed record GetEventsQuery(long After, int? Take) : IQuery<Result<EventPage>>;

public sealed class GetEventsHandler(IStorageStore store, TimeProvider clock, IOptions<StorageOptions> options) : IQueryHandler<GetEventsQuery, Result<EventPage>>
{
    public const int MaxTake = 500;

    public async ValueTask<Result<EventPage>> Handle(GetEventsQuery query, CancellationToken ct)
    {
        var take = Math.Clamp(query.Take ?? 100, 1, MaxTake);
        var after = Math.Max(0, query.After);
        var events = await store.EventsAsync(after, clock.GetUtcNow() - options.Value.EventDelay, take + 1, ct);
        var page = events.Take(take).Select(StorageEventDto.From).ToList();
        return new EventPage(page, page.Count > 0 ? page[^1].Id : after, events.Count > take);
    }
}

/// <summary>
/// Writes every <see cref="ItemEvent"/> to the feed, and publishes the ones other modules react to as platform
/// integration events (<see cref="StorageIntegration"/>), both in the save that raised it.
/// </summary>
public sealed class ItemEventWriter(IStorageStore store, IIntegrationEvents? events = null) : IDomainEventHandler<ItemEvent>
{
    public Task HandleAsync(ItemEvent domainEvent, CancellationToken cancellationToken)
    {
        store.Add(StorageEvent.From(domainEvent));
        if (events is not null && StorageIntegration.TypeOf(domainEvent.Type) is { } type)
            events.Publish(type, StorageIntegration.Data(domainEvent), $"item:{domainEvent.ItemId:D}");
        return Task.CompletedTask;
    }
}

/// <summary>
/// The integration events Storage publishes (<c>storage.*.v1</c>), each with a <see cref="StorageItemChanged"/>. Only
/// what other modules need: new versions, deletions and purges, holds and tiers. The feed (<c>GET /events</c>) has all.
/// </summary>
public static class StorageIntegration
{
    public const string FileVersioned = "storage.file-versioned.v1";
    public const string ItemDeleted = "storage.item-deleted.v1";
    public const string ItemRestored = "storage.item-restored.v1";
    public const string ItemPurged = "storage.item-purged.v1";
    public const string HoldChanged = "storage.hold-changed.v1";
    public const string VersionsPruned = "storage.versions-pruned.v1";
    public const string TierChanged = "storage.tier-changed.v1";

    public static string? TypeOf(string feedType) => feedType switch
    {
        StorageEventTypes.Versioned => FileVersioned,
        StorageEventTypes.Deleted => ItemDeleted,
        StorageEventTypes.Restored => ItemRestored,
        StorageEventTypes.Purged => ItemPurged,
        StorageEventTypes.HoldPlaced or StorageEventTypes.HoldReleased => HoldChanged,
        StorageEventTypes.VersionsPruned => VersionsPruned,
        StorageEventTypes.Tiered => TierChanged,
        _ => null
    };

    public static StorageItemChanged Data(ItemEvent e) =>
        new(e.Type, e.ItemId, e.Kind.ToString(), e.Name, e.ParentId, e.FileVersion, e.By, e.At, e.Detail);
}

/// <summary>
/// The data of every <c>storage.*.v1</c> event: <see cref="Change"/> is the feed's type (<c>hold.placed</c>,
/// <c>hold.released</c>, <c>file.tiered</c>, ...), <see cref="Detail"/> as in the feed.
/// </summary>
public sealed record StorageItemChanged(string Change, Guid ItemId, string Kind, string Name, Guid? ParentId, int? FileVersion, string By,
    DateTimeOffset At, string? Detail);
