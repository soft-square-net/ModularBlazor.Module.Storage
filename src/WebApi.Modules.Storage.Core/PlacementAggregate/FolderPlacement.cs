using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;

/// <summary>
/// Where the new blobs of one folder (and of the folders below it, unless one of them has a placement of its own) are written:
/// a named connection, a bucket in it and a key prefix, per tier. An archive collection is the typical user: one bucket per
/// tier, a prefix per collection. It replaces the tenant's placement wholesale for the files uploaded or imported into the
/// folder; it never moves what is there already (those blobs keep the location they were written to), and blobs written under
/// it (<see cref="Blob.PlacementId"/>) stay out of the tenant's own move. A tier left empty is not configured for these blobs.
/// </summary>
public sealed class FolderPlacement : AggregateRoot<Guid>, ITenantOwned
{
    public const int ConnectionLength = 64;
    public const int BucketLength = 63;
    public const int PrefixLength = 200;
    public const int UserIdLength = 128;

    private FolderPlacement() { } // EF Core

    public string TenantId { get; set; } = "";
    /// <summary>The folder (one placement per folder).</summary>
    public Guid FolderId { get; private set; }
    public string Connection { get; private set; } = "";
    public string? Bucket { get; private set; }
    public string? Prefix { get; private set; }
    public string? CoolConnection { get; private set; }
    public string? CoolBucket { get; private set; }
    public string? CoolPrefix { get; private set; }
    public string? ArchiveConnection { get; private set; }
    public string? ArchiveBucket { get; private set; }
    public string? ArchivePrefix { get; private set; }
    public string? DeepConnection { get; private set; }
    public string? DeepBucket { get; private set; }
    public string? DeepPrefix { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";
    /// <summary>Concurrency token: a changed placement and a blob written under it never both win.</summary>
    public int Version { get; private set; }

    public static FolderPlacement Create(Guid folderId, string connection, string? bucket, string? prefix, string by, DateTimeOffset now)
    {
        var placement = new FolderPlacement { Id = Guid.CreateVersion7(now), FolderId = folderId };
        placement.Set(connection, bucket, prefix, by, now);
        return placement;
    }

    /// <summary>Sets where the folder's blobs go. The connection is required ("local": the module's disk); a bucket too, except on the disk.</summary>
    public void Set(string connection, string? bucket, string? prefix, string by, DateTimeOffset now)
    {
        var (c, b, p) = Parts(connection, bucket, prefix);
        if (c is null) throw new DomainException("A folder placement names a connection.");
        if (b is null && !c.Equals("local", StringComparison.OrdinalIgnoreCase)) throw new DomainException("A folder placement names a bucket.");
        (Connection, Bucket, Prefix) = (c, b, p);
        Touch(by, now);
    }

    /// <summary>Sets where one tier other than Hot keeps the folder's blobs (all three empty: the tier is not configured).</summary>
    public void SetTier(StorageTier tier, string? connection, string? bucket, string? prefix, string by, DateTimeOffset now)
    {
        if (tier == StorageTier.Hot) throw new DomainException("The Hot tier is the placement itself.");
        var (c, b, p) = Parts(connection, bucket, prefix);
        if (tier == StorageTier.Cool) (CoolConnection, CoolBucket, CoolPrefix) = (c, b, p);
        else if (tier == StorageTier.Archive) (ArchiveConnection, ArchiveBucket, ArchivePrefix) = (c, b, p);
        else (DeepConnection, DeepBucket, DeepPrefix) = (c, b, p);
        Touch(by, now);
    }

    private void Touch(string by, DateTimeOffset now)
    {
        UpdatedAt = now;
        var who = string.IsNullOrWhiteSpace(by) ? "system" : by.Trim();
        UpdatedBy = who.Length > UserIdLength ? who[..UserIdLength] : who;
        Version++;
    }

    private static (string? Connection, string? Bucket, string? Prefix) Parts(string? connection, string? bucket, string? prefix)
    {
        var c = Text(connection, ConnectionLength, "connection");
        var b = Text(bucket, BucketLength, "bucket");
        var path = (prefix ?? "").Replace('\\', '/').Trim().Trim('/');
        var p = path.Length == 0 ? null : Text(path + "/", PrefixLength, "prefix");
        if (p is not null && (p.Contains('|') || p.Contains("//") || p.Split('/').Any(s => s is "." or "..")))
            throw new DomainException("The prefix may not contain '|', empty segments, '.' or '..'.");
        if (c is not null && c.Contains('|')) throw new DomainException("A connection name may not contain '|'.");
        if (b is not null && b.Contains('|')) throw new DomainException("A bucket name may not contain '|'.");
        return (c, b, p);
    }

    private static string? Text(string? value, int max, string what)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is { Length: var n } && n > max ? throw new DomainException($"The {what} is at most {max} characters.") : text;
    }
}
