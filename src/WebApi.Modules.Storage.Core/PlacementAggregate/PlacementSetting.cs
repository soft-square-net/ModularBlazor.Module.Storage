namespace soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;

/// <summary>
/// The tenant's own default placement, set by a platform admin on the Storage connections page: where the tenant's new
/// blobs are written (a named connection, a bucket in it and a key prefix) and its quota. One row per tenant at most;
/// each value left empty falls back to the host's settings (<c>Storage:Tenants:{tenant}</c>, then <c>Storage:Default</c>).
/// Blobs remember the location they were written to, so a change moves only new files.
/// </summary>
public sealed class PlacementSetting : AggregateRoot<Guid>, ITenantOwned
{
    public const int ConnectionLength = 64;
    public const int BucketLength = 63;
    public const int PrefixLength = 200;
    public const int UserIdLength = 128;

    private PlacementSetting() { } // EF Core

    public string TenantId { get; set; } = "";
    public string? Connection { get; private set; }
    public string? Bucket { get; private set; }
    public string? Prefix { get; private set; }
    /// <summary>Bytes the tenant may keep; null: the host's setting; 0: no limit.</summary>
    public long? Quota { get; private set; }

    /// <summary>The Cool tier's own placement (all three empty: the host's, if any).</summary>
    public string? CoolConnection { get; private set; }
    public string? CoolBucket { get; private set; }
    public string? CoolPrefix { get; private set; }

    /// <summary>The Archive tier's own placement (all three empty: the host's, if any).</summary>
    public string? ArchiveConnection { get; private set; }
    public string? ArchiveBucket { get; private set; }
    public string? ArchivePrefix { get; private set; }

    /// <summary>The Deep tier's own placement (all three empty: the host's, if any).</summary>
    public string? DeepConnection { get; private set; }
    public string? DeepBucket { get; private set; }
    public string? DeepPrefix { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static PlacementSetting Create(string by, DateTimeOffset now) =>
        new() { Id = Guid.CreateVersion7(now), UpdatedAt = now, UpdatedBy = By(by) };

    /// <summary>Sets every value (empty: back to the host's setting).</summary>
    public void Set(string? connection, string? bucket, string? prefix, long? quota, string by, DateTimeOffset now)
    {
        Connection = Text(connection, ConnectionLength, "connection");
        Bucket = Text(bucket, BucketLength, "bucket");
        var p = (prefix ?? "").Replace('\\', '/').Trim().Trim('/');
        Prefix = p.Length == 0 ? null : Text(p + "/", PrefixLength, "prefix");
        if (Prefix is not null && (Prefix.Contains('|') || Prefix.Contains("//") || Prefix.Split('/').Any(s => s is "." or "..")))
            throw new DomainException("The prefix may not contain '|', empty segments, '.' or '..'.");
        if (Connection is not null && Connection.Contains('|')) throw new DomainException("A connection name may not contain '|'.");
        if (quota is < 0) throw new DomainException("The quota cannot be negative.");
        Quota = quota;
        UpdatedAt = now;
        UpdatedBy = By(by);
    }

    /// <summary>Sets where one tier other than Hot keeps its blobs (empty: back to the host's setting).</summary>
    public void SetTier(Core.BlobAggregate.StorageTier tier, string? connection, string? bucket, string? prefix, string by, DateTimeOffset now)
    {
        if (tier == Core.BlobAggregate.StorageTier.Hot) throw new DomainException("The Hot tier is the placement itself.");
        var c = Text(connection, ConnectionLength, "connection");
        var b = Text(bucket, BucketLength, "bucket");
        var p = (prefix ?? "").Replace('\\', '/').Trim().Trim('/');
        var pre = p.Length == 0 ? null : Text(p + "/", PrefixLength, "prefix");
        if (pre is not null && (pre.Contains('|') || pre.Contains("//") || pre.Split('/').Any(s => s is "." or "..")))
            throw new DomainException("The prefix may not contain '|', empty segments, '.' or '..'.");
        if (c is not null && c.Contains('|')) throw new DomainException("A connection name may not contain '|'.");
        if (tier == Core.BlobAggregate.StorageTier.Cool) (CoolConnection, CoolBucket, CoolPrefix) = (c, b, pre);
        else if (tier == Core.BlobAggregate.StorageTier.Archive) (ArchiveConnection, ArchiveBucket, ArchivePrefix) = (c, b, pre);
        else (DeepConnection, DeepBucket, DeepPrefix) = (c, b, pre);
        UpdatedAt = now;
        UpdatedBy = By(by);
    }

    /// <summary>Whether a tier other than Hot has a placement of its own.</summary>
    public bool HasTiers => CoolConnection is not null || CoolBucket is not null || ArchiveConnection is not null || ArchiveBucket is not null
        || DeepConnection is not null || DeepBucket is not null;

    /// <summary>Whether nothing is set any more (the row can go).</summary>
    public bool IsEmpty => Connection is null && Bucket is null && Prefix is null && Quota is null
        && !HasTiers;

    private static string? Text(string? value, int max, string what)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is { Length: var n } && n > max ? throw new DomainException($"The {what} is at most {max} characters.") : text;
    }

    private static string By(string by)
    {
        var who = string.IsNullOrWhiteSpace(by) ? "system" : by.Trim();
        return who.Length > UserIdLength ? who[..UserIdLength] : who;
    }
}
