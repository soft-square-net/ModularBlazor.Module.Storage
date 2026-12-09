using System.Text.RegularExpressions;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;

/// <summary>
/// A named blob connection as the admin page shows it: never its secret key (only whether one is set), and its access
/// key masked. <paramref name="Kind"/>: <c>S3</c> (Amazon S3, MinIO, any S3 server), <c>Folder</c> (a Local connection)
/// or <c>Disk</c> (the module's own local disk, <c>local</c>, which has no buckets).
/// </summary>
public sealed record ConnectionDto(string Name, string Kind, string? ServiceUrl, string? Region, string? PublicUrl, bool ForcePathStyle,
    string? AccessKey, bool HasSecretKey, bool CreateBucket, string? StorageClass, string? Root)
{
    /// <summary>The placements that write to this connection ("default", "tenant acme", ...).</summary>
    public IReadOnlyList<string> UsedBy { get; init; } = [];

    /// <summary><c>Host</c>: made in the host's settings; <c>Tenant</c>: made by the tenant on the connections page.</summary>
    public string Source { get; init; } = "Host";

    /// <summary>A tenant-owned connection's id (null for the host's).</summary>
    public Guid? Id { get; init; }

    /// <summary>A tenant-owned connection's kind of server: AwsS3, MinIO or S3Compatible.</summary>
    public string? Provider { get; init; }

    /// <summary><c>Keys</c>, <c>HostIdentity</c> or <c>AssumeRole</c> (an S3 connection without an access key uses the host identity).</summary>
    public string? CredentialMode { get; init; }

    /// <summary>AssumeRole: the role, and the external id its trust policy asks for (neither is a secret).</summary>
    public string? RoleArn { get; init; }
    public string? ExternalId { get; init; }

    /// <summary>When the keys were last replaced; null when never (or not a tenant's own connection).</summary>
    public DateTimeOffset? RotatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>One thing a probe or a bucket creation did: <c>Status</c> is <c>ok</c>, <c>failed</c>, <c>skipped</c> (the server does not support it) or <c>info</c>.</summary>
public sealed record ProbeStepDto(string Step, string Status, string? Message);

/// <summary>
/// What a connection test found, step by step: the bucket exists (<c>HeadBucket</c>), a probe object can be written, read and
/// deleted, and a download link can be signed. Without a bucket it only lists the buckets, and a key that cannot list is no
/// failure (a key for one bucket cannot).
/// </summary>
public sealed record ConnectionProbeDto(string Connection, string? Bucket, bool Ok, long Milliseconds, IReadOnlyList<ProbeStepDto> Steps);

/// <summary>Server-side encryption of a new bucket.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<BucketEncryption>))]
public enum BucketEncryption
{
    None,
    /// <summary>SSE-S3 (AES-256, keys kept by the server).</summary>
    S3,
    /// <summary>SSE-KMS with a key (<see cref="BucketCreateOptions.KmsKeyId"/>, or the account's default aws/s3 key).</summary>
    Kms
}

/// <summary>
/// What a new bucket gets. Block public access is always on. <see cref="ObjectLock"/> can only be set when the bucket is
/// made (it also turns versioning on); the default retention, when given, is in governance mode, which an admin can bypass.
/// <see cref="AdminAccessKey"/> and <see cref="AdminSecretKey"/>: a one-time credential that may create buckets (the
/// connection's own key usually may not); used for this call only, never stored, never returned.
/// </summary>
public sealed record BucketCreateOptions(BucketEncryption Encryption = BucketEncryption.S3, string? KmsKeyId = null, bool Versioning = true,
    bool ObjectLock = false, int? ObjectLockDays = null, IReadOnlyDictionary<string, string>? Tags = null,
    string? AdminAccessKey = null, string? AdminSecretKey = null)
{
    public const int MaxTags = 10;

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"Encryption = {Encryption}, Versioning = {Versioning}, ObjectLock = {ObjectLock}, AdminAccessKey = {(AdminAccessKey is null ? "" : "[hidden]")}, AdminSecretKey = {(AdminSecretKey is null ? "" : "[hidden]")}");
        return true;
    }

    /// <summary>Why these options cannot be used, or null.</summary>
    public string? Problem()
    {
        if (ObjectLockDays is <= 0 or > 36500) return "The object lock retention is 1 to 36500 days.";
        if (ObjectLockDays is not null && !ObjectLock) return "A retention needs object lock.";
        if (Encryption != BucketEncryption.Kms && !string.IsNullOrWhiteSpace(KmsKeyId)) return "A KMS key needs encryption with KMS.";
        if (Tags is { Count: > MaxTags }) return $"At most {MaxTags} tags.";
        foreach (var (key, value) in Tags ?? new Dictionary<string, string>())
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || (value ?? "").Length > 256) return "A tag key has 1 to 128 characters and a value at most 256.";
        if (string.IsNullOrWhiteSpace(AdminAccessKey) != string.IsNullOrWhiteSpace(AdminSecretKey)) return "A one-time credential needs both its access key and its secret key.";
        return null;
    }
}

/// <summary>A bucket made with options: what was applied (<c>ok</c>), what the server cannot do (<c>skipped</c>) and what failed.</summary>
public sealed record BucketCreatedDto(string Name, DateTimeOffset CreatedAt, IReadOnlyList<ProbeStepDto> Steps);

/// <summary>What a connection test found: whether the server answered, how fast, and how many buckets it lists.</summary>
public sealed record ConnectionTestDto(string Connection, bool Ok, long Milliseconds, string Message, int? Buckets);

/// <summary>
/// A bucket of a connection (a folder of a Folder connection), and the placements that write to it:
/// "default", "tenant acme", "tenant acme (cool tier)".
/// </summary>
public sealed record BucketDto(string Name, DateTimeOffset? CreatedAt, IReadOnlyList<string> UsedBy);

/// <summary>Who may read a bucket's objects without a signed link.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<BucketAccess>))]
public enum BucketAccess
{
    /// <summary>No bucket policy: only signed requests (and presigned links) read objects. What Storage needs.</summary>
    Private,
    /// <summary>A policy that lets anyone read every object (s3:GetObject for "*"), and nothing else.</summary>
    PublicRead,
    /// <summary>Some other policy, set outside this page; <see cref="BucketAccessDto.Anonymous"/> says whether it opens anything to everyone.</summary>
    Custom
}

/// <summary>
/// A bucket's access: its policy (as the server returns it), whether it lets anonymous callers in, and its CORS origins
/// (GET/HEAD from those origins). <paramref name="CorsSupported"/> false: the server answers per-bucket CORS calls
/// with NotImplemented (MinIO sets CORS for the whole server, MINIO_API_CORS_ALLOW_ORIGIN).
/// </summary>
public sealed record BucketAccessDto(string Connection, string Bucket, BucketAccess Access, bool Anonymous, string? Policy, bool CorsSupported,
    IReadOnlyList<string> CorsOrigins);

/// <summary>
/// Buckets on the configured connections (Infrastructure: the AWS S3 SDK, which MinIO speaks too, and folders for Local
/// connections). Connections themselves stay in the host's settings: their secrets never pass through here.
/// </summary>
public interface IBucketAdmin
{
    IReadOnlyList<ConnectionDto> Connections();
    /// <summary>The host's connections and, inside a tenant, the tenant's own (which win over a host connection of the same name).</summary>
    Task<IReadOnlyList<ConnectionDto>> ConnectionsAsync(CancellationToken ct);
    /// <summary>Tries what the connection will really do: with a bucket, head it and write, read and delete a probe object; without, list the buckets.</summary>
    Task<Result<ConnectionProbeDto>> ProbeAsync(string connection, string? bucket, CancellationToken ct);
    /// <summary>Makes a bucket: private (public access blocked), and with <paramref name="options"/>'s encryption, versioning, object lock and tags.</summary>
    Task<Result<BucketCreatedDto>> CreateAsync(string connection, string bucket, BucketCreateOptions options, CancellationToken ct);
    /// <summary>Probes keys that are not saved yet (a rotation): same steps, and the keys are never kept.</summary>
    Task<Result<ConnectionProbeDto>> ProbeKeysAsync(string connection, string accessKey, string secretKey, string? bucket, CancellationToken ct);
    Task<Result<ConnectionTestDto>> TestAsync(string connection, CancellationToken ct);
    Task<Result<IReadOnlyList<(string Name, DateTimeOffset? CreatedAt)>>> ListAsync(string connection, CancellationToken ct);
    Task<Result<bool>> ExistsAsync(string connection, string bucket, CancellationToken ct);
    Task<Result> CreateAsync(string connection, string bucket, CancellationToken ct);
    /// <summary>Deletes an empty bucket; a bucket with objects (or unfinished uploads) is refused.</summary>
    Task<Result> DeleteAsync(string connection, string bucket, CancellationToken ct);
    Task<Result<BucketAccessDto>> GetAccessAsync(string connection, string bucket, CancellationToken ct);
    Task<Result> SetPublicReadAsync(string connection, string bucket, bool publicRead, CancellationToken ct);
    /// <summary>GET/HEAD from <paramref name="origins"/>; none removes the bucket's CORS rules.</summary>
    Task<Result> SetCorsAsync(string connection, string bucket, IReadOnlyList<string> origins, CancellationToken ct);
}

/// <summary>A placement that writes to a connection (and bucket): who, as "default" or "tenant {id}" (+ " (cool tier)").</summary>
public sealed record PlacementUse(string Who, string? Connection, string? Bucket);

/// <summary>
/// Every placement in use: the host's settings and each active tenant's own setting (read in a scope of that tenant).
/// Web implements it (it needs tenant scopes).
/// </summary>
public interface IPlacementCensus
{
    Task<IReadOnlyList<PlacementUse>> AllAsync(CancellationToken ct);
}

/// <summary>S3 bucket naming rules (Amazon's general purpose buckets; MinIO follows them).</summary>
public static partial class BucketNames
{
    public static string? Problem(string? name)
    {
        var n = name ?? "";
        if (n.Length is < 3 or > 63) return "A bucket name has 3 to 63 characters.";
        if (!Pattern().IsMatch(n)) return "A bucket name has lower-case letters, digits, dots and hyphens, and starts and ends with a letter or a digit.";
        if (n.Contains("..") || n.Contains(".-") || n.Contains("-.")) return "A bucket name has no two dots in a row, and no dot next to a hyphen.";
        if (IpLike().IsMatch(n)) return "A bucket name cannot look like an IP address.";
        if (n.StartsWith("xn--") || n.StartsWith("sthree-") || n.EndsWith("-s3alias") || n.EndsWith("--ol-s3"))
            return "A bucket name cannot start with xn-- or sthree-, or end with -s3alias or --ol-s3.";
        return null;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]*[a-z0-9]$")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")]
    private static partial Regex IpLike();
}

/// <summary>A CORS origin: scheme://host[:port], or "*".</summary>
public static class CorsOrigins
{
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? origins, out string? problem)
    {
        problem = null;
        var list = new List<string>();
        foreach (var raw in origins ?? [])
        {
            var o = (raw ?? "").Trim().TrimEnd('/');
            if (o.Length == 0) continue;
            if (o != "*" && !(Uri.TryCreate(o, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                              && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0))
            {
                problem = $"'{o}' is not an origin (https://host or http://host:port) or \"*\".";
                return [];
            }
            if (!list.Contains(o, StringComparer.OrdinalIgnoreCase)) list.Add(o);
        }
        if (list.Count > 20) problem = "At most 20 origins.";
        return list;
    }
}
