namespace soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;

/// <summary>How fast a restore is asked for (S3 retrieval tiers; Bulk is the cheapest and slowest). Providers without restore ignore it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RestoreSpeed>))]
public enum RestoreSpeed
{
    /// <summary>Hours to about two days on DEEP_ARCHIVE; the cheapest.</summary>
    Bulk,
    /// <summary>Hours (3-5 on GLACIER, up to 12 on DEEP_ARCHIVE).</summary>
    Standard,
    /// <summary>Minutes (GLACIER only); the dearest.</summary>
    Expedited
}

[JsonConverter(typeof(JsonStringEnumConverter<RestoreStatus>))]
public enum RestoreStatus
{
    /// <summary>Asked for; the processor has not yet passed it to the provider.</summary>
    Requested,
    /// <summary>The provider is restoring the bytes (a temporary copy is being made).</summary>
    InProgress,
    /// <summary>The bytes can be read until <see cref="RestoreRequest.AvailableUntil"/>.</summary>
    Ready,
    /// <summary>The temporary copy has gone; ask again.</summary>
    Expired,
    /// <summary>The provider refused or could not restore (see <see cref="RestoreRequest.Detail"/>).</summary>
    Failed,
    /// <summary>The requester (or a lifecycle manager) withdrew the request before it was ready.</summary>
    Cancelled
}

/// <summary>
/// A request to make the bytes of a Deep-tier file version readable: the request, the wait (the provider restores in the
/// background, minutes to two days), a temporary copy available for <see cref="Days"/> days from the moment it is ready, and a
/// notice (<c>storage.restore-ready.v1</c>) when it is. One blob has at most one active request per requester; the provider is
/// asked once per blob. While one request of a blob is <see cref="RestoreStatus.Ready"/>, anybody who may read the file may read it.
/// The unit and collection the file is charged to, the provider and the size are kept so the cost report can attribute the restore
/// without the file (it may be gone by then).
/// </summary>
public sealed class RestoreRequest : AggregateRoot<Guid>, ITenantOwned
{
    public const int ProviderLength = 20;
    public const int ReasonLength = 300;
    public const int DetailLength = 300;
    public const int MaxDays = 365;

    private RestoreRequest() { } // EF Core

    public string TenantId { get; set; } = "";
    public Guid ItemId { get; private set; }
    public int Version { get; private set; }
    public string BlobKey { get; private set; } = "";
    public long Size { get; private set; }
    public RestoreSpeed Speed { get; private set; }
    /// <summary>How many days the restored copy stays available once ready.</summary>
    public int Days { get; private set; }
    public RestoreStatus Status { get; private set; }
    public string Provider { get; private set; } = "";
    /// <summary>The unit (org) and the collection folder the file is charged to, for the cost report; null when it has none.</summary>
    public Guid? UnitId { get; private set; }
    public Guid? CollectionId { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public string? Reason { get; private set; }
    /// <summary>When the provider accepted the restore (this is what the restore cost report counts).</summary>
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? ReadyAt { get; private set; }
    public DateTimeOffset? AvailableUntil { get; private set; }
    public DateTimeOffset? LastCheckedAt { get; private set; }
    public DateTimeOffset? NotifiedAt { get; private set; }
    public string? Detail { get; private set; }

    public bool IsActive => Status is RestoreStatus.Requested or RestoreStatus.InProgress or RestoreStatus.Ready;

    public static RestoreRequest Create(Guid itemId, int version, string blobKey, long size, RestoreSpeed speed, int days, string provider,
        Guid? unitId, Guid? collectionId, string by, string? reason, DateTimeOffset now)
    {
        if (days is < 1 or > MaxDays) throw new DomainException($"A restored copy stays between 1 and {MaxDays} days.");
        return new RestoreRequest
        {
            Id = Guid.CreateVersion7(now), ItemId = itemId, Version = version, BlobKey = blobKey, Size = size, Speed = speed, Days = days,
            Status = RestoreStatus.Requested, Provider = provider.Length > ProviderLength ? provider[..ProviderLength] : provider,
            UnitId = unitId, CollectionId = collectionId, RequestedBy = by.Length > 128 ? by[..128] : by, RequestedAt = now,
            Reason = Cut(reason, ReasonLength)
        };
    }

    /// <summary>The provider took the restore.</summary>
    public void Started(DateTimeOffset now)
    {
        if (Status != RestoreStatus.Requested) return;
        Status = RestoreStatus.InProgress;
        StartedAt = now;
        LastCheckedAt = now;
    }

    /// <summary>The temporary copy can be read until <paramref name="until"/>.</summary>
    public void BecameReady(DateTimeOffset now, DateTimeOffset until)
    {
        if (!IsActive) return;
        Status = RestoreStatus.Ready;
        StartedAt ??= now;
        ReadyAt ??= now;
        AvailableUntil = until;
        LastCheckedAt = now;
    }

    public void Checked(DateTimeOffset now) => LastCheckedAt = now;

    /// <summary>The requester was told (once).</summary>
    public void Notified(DateTimeOffset now) => NotifiedAt ??= now;

    public void Expire(DateTimeOffset now)
    {
        if (Status != RestoreStatus.Ready) return;
        Status = RestoreStatus.Expired;
        LastCheckedAt = now;
    }

    public void Fail(string detail, DateTimeOffset now)
    {
        if (!IsActive) return;
        Status = RestoreStatus.Failed;
        Detail = Cut(detail, DetailLength);
        LastCheckedAt = now;
    }

    public void Cancel(DateTimeOffset now)
    {
        if (Status is not (RestoreStatus.Requested or RestoreStatus.InProgress)) throw new DomainException("Only a restore that is not ready yet can be cancelled.");
        Status = RestoreStatus.Cancelled;
        LastCheckedAt = now;
    }

    /// <summary>Whether the restored copy can be read at <paramref name="now"/>.</summary>
    public bool IsReadable(DateTimeOffset now) => Status == RestoreStatus.Ready && AvailableUntil is { } until && until > now;

    private static string? Cut(string? text, int max) => string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { } t && t.Length > max ? t[..max] : text.Trim();
}
