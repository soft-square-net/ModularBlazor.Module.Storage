using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Tenancy;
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
public sealed class ItemEventWriter(IStorageStore store, IIntegrationEvents? events = null, ITenantContext? tenant = null) : IDomainEventHandler<ItemEvent>
{
    public Task HandleAsync(ItemEvent domainEvent, CancellationToken cancellationToken)
    {
        store.Add(StorageEvent.From(domainEvent));
        if (events is not null && StorageIntegration.TypeOf(domainEvent) is { } type)
            events.Publish(type, StorageIntegration.Data(domainEvent, tenant?.TenantId ?? ""), $"item:{domainEvent.ItemId:D}");
        return Task.CompletedTask;
    }
}

/// <summary>
/// The integration events Storage publishes (<c>storage.*.v1</c>), each with a <see cref="StorageItemChanged"/>, but
/// the takedown pair with their own data (<see cref="StorageFileWithdrawn"/>, <see cref="StorageFileReinstated"/>).
/// Only what other modules need: new files, new versions, deletions and purges, holds and tiers, withdrawals. The feed
/// (<c>GET /events</c>) has all.
/// </summary>
public static class StorageIntegration
{
    /// <summary>A file was created (its first version): the upload, a copy, an import. Folders publish nothing.</summary>
    public const string FileCreated = "storage.file-created.v1";
    public const string FileVersioned = "storage.file-versioned.v1";
    public const string ItemDeleted = "storage.item-deleted.v1";
    public const string ItemRestored = "storage.item-restored.v1";
    public const string ItemPurged = "storage.item-purged.v1";
    public const string HoldChanged = "storage.hold-changed.v1";
    public const string VersionsPruned = "storage.versions-pruned.v1";
    public const string TierChanged = "storage.tier-changed.v1";
    public const string FileWithdrawn = "storage.file-withdrawn.v1";
    public const string FileReinstated = "storage.file-reinstated.v1";
    /// <summary>A Deep-tier file's restore is ready: Archiving and Elsa tell the requester.</summary>
    public const string RestoreReady = "storage.restore-ready.v1";

    /// <summary>The integration event for a feed event: a created file is <see cref="FileCreated"/>, a created folder has none.</summary>
    public static string? TypeOf(ItemEvent e) =>
        e.Type == StorageEventTypes.Created ? (e.Kind == ItemKind.File ? FileCreated : null) : TypeOf(e.Type);

    public static string? TypeOf(string feedType) => feedType switch
    {
        StorageEventTypes.Versioned => FileVersioned,
        StorageEventTypes.Deleted => ItemDeleted,
        StorageEventTypes.Restored => ItemRestored,
        StorageEventTypes.Purged => ItemPurged,
        StorageEventTypes.HoldPlaced or StorageEventTypes.HoldReleased => HoldChanged,
        StorageEventTypes.VersionsPruned => VersionsPruned,
        StorageEventTypes.Tiered => TierChanged,
        StorageEventTypes.Withdrawn => FileWithdrawn,
        StorageEventTypes.Reinstated => FileReinstated,
        StorageEventTypes.RestoreReady => RestoreReady,
        _ => null
    };

    public static object Data(ItemEvent e, string tenantId = "") => e.Type switch
    {
        StorageEventTypes.Withdrawn => new StorageFileWithdrawn(tenantId, e.ItemId, e.FileVersion, e.Detail ?? "", e.At),
        StorageEventTypes.Reinstated => new StorageFileReinstated(tenantId, e.ItemId, e.FileVersion, e.At),
        StorageEventTypes.RestoreReady => StorageRestoreReady.From(tenantId, e),
        _ => new StorageItemChanged(e.Type, e.ItemId, e.Kind.ToString(), e.Name, e.ParentId, e.FileVersion, e.By, e.At, e.Detail)
    };
}

/// <summary>
/// <c>storage.file-withdrawn.v1</c>: a file (<see cref="Version"/> null: every version) or one version was withdrawn;
/// <see cref="Reason"/> is <c>legal</c>, <c>rights</c> or <c>editorial</c>. Content replaces it in live posts.
/// </summary>
public sealed record StorageFileWithdrawn(string TenantId, Guid ItemId, int? Version, string Reason, DateTimeOffset At);

/// <summary><c>storage.file-reinstated.v1</c>: a withdrawal ended; nothing is put back in posts automatically.</summary>
public sealed record StorageFileReinstated(string TenantId, Guid ItemId, int? Version, DateTimeOffset At);

/// <summary>
/// <c>storage.restore-ready.v1</c>: the restore <see cref="RequestId"/> asked for by <see cref="RequestedBy"/> is ready; the
/// version can be read until <see cref="AvailableUntil"/>.
/// </summary>
public sealed record StorageRestoreReady(string TenantId, Guid RequestId, Guid ItemId, int? Version, string RequestedBy, DateTimeOffset AvailableUntil, DateTimeOffset At)
{
    public static string Detail(Guid requestId, string requestedBy, DateTimeOffset until) => $"{requestId:D}|{requestedBy}|{until:O}";

    public static StorageRestoreReady From(string tenantId, ItemEvent e)
    {
        var parts = (e.Detail ?? "").Split('|', 3);
        return new StorageRestoreReady(tenantId, parts.Length > 0 && Guid.TryParse(parts[0], out var id) ? id : Guid.Empty, e.ItemId, e.FileVersion,
            parts.Length > 1 ? parts[1] : e.By,
            parts.Length > 2 && DateTimeOffset.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var until) ? until : e.At,
            e.At);
    }
}

/// <summary>
/// The data of every <c>storage.*.v1</c> event: <see cref="Change"/> is the feed's type (<c>hold.placed</c>,
/// <c>hold.released</c>, <c>file.tiered</c>, ...), <see cref="Detail"/> as in the feed.
/// </summary>
public sealed record StorageItemChanged(string Change, Guid ItemId, string Kind, string Name, Guid? ParentId, int? FileVersion, string By,
    DateTimeOffset At, string? Detail);
