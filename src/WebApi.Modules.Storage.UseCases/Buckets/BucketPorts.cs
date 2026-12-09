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
}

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
