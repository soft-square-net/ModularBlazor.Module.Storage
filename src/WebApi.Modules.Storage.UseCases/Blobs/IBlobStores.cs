namespace soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

/// <summary>
/// The blob stores, by location. A location names a connection, a bucket and a prefix
/// (<c>connection|bucket|prefix</c>); the empty location is the local disk of "Storage:Local", where every blob of
/// phase 1 lives. Blobs and uploads keep the location they were written to.
/// </summary>
public interface IBlobStores
{
    /// <summary>The store of a location; throws when its connection is not configured (any more).</summary>
    IBlobStore Get(string location);

    /// <summary>
    /// Whose connection <paramref name="connection"/> is for the current tenant: the host's (every tenant has it), the tenant's own
    /// (only it can read the bytes), or none. The empty name and "local" are the module's disk, the host's.
    /// </summary>
    ConnectionOrigin OriginOf(string connection) => ConnectionOrigin.Host;

    /// <summary>
    /// The kind of provider a connection talks to (<c>PriceProviders</c>: AwsS3, MinIO, S3Compatible or Local), for the tier lists and
    /// the price table. The empty name and "local" are the module's disk.
    /// </summary>
    string ProviderOf(string connection) => Core.CostAggregate.PriceProviders.S3Compatible;

    /// <summary>The storage class a connection writes new objects with (null: the bucket's default, or a connection without classes).</summary>
    string? StorageClassOf(string connection) => null;
}

/// <summary>Whose a connection is (see <see cref="IBlobStores.OriginOf"/>).</summary>
public enum ConnectionOrigin
{
    /// <summary>No connection of this name.</summary>
    None,
    /// <summary>The host's (<c>Storage:Connections:{name}</c> or the local disk): every tenant resolves it to the same server.</summary>
    Host,
    /// <summary>The tenant's own: another tenant cannot use it, and its name means something else there.</summary>
    Tenant
}

public static class BlobLocations
{
    public const int MaxLength = 300;

    /// <summary>
    /// The connection name of the local disk of "Storage:Local" (reserved): a tenant whose default is a bucket keeps
    /// its files on the disk with <c>Storage:Tenants:{tenant}:Connection = local</c>.
    /// </summary>
    public const string LocalDisk = "local";

    /// <summary>The location a placement writes to.</summary>
    public static string Of(BlobPlacement placement)
    {
        if (string.IsNullOrWhiteSpace(placement.Connection) || placement.Connection.Trim().Equals(LocalDisk, StringComparison.OrdinalIgnoreCase))
            return "";
        var location = $"{placement.Connection.Trim()}|{placement.Bucket?.Trim()}|{NormalizePrefix(placement.Prefix)}";
        return location.Length <= MaxLength ? location : throw new InvalidOperationException("The storage location is too long.");
    }

    /// <summary>The parts of a location; the empty location has no connection.</summary>
    public static (string Connection, string Bucket, string Prefix) Parse(string location)
    {
        if (string.IsNullOrEmpty(location)) return ("", "", "");
        var parts = location.Split('|');
        return parts.Length == 3 ? (parts[0], parts[1], parts[2]) : throw new InvalidOperationException($"Invalid storage location '{location}'.");
    }

    /// <summary>"" or "a/b/" (no leading slash, one trailing slash).</summary>
    public static string NormalizePrefix(string? prefix)
    {
        var p = (prefix ?? "").Replace('\\', '/').Trim().Trim('/');
        return p.Length == 0 ? "" : p + "/";
    }
}

public static class BlobHashing
{
    /// <summary>Reads a blob through and returns its SHA-256 (hex) and length; null when the store has no such object.</summary>
    public static async Task<(string Sha256, long Length)?> HashAsync(IBlobStore store, string key, CancellationToken ct)
    {
        var content = await store.OpenAsync(key, ct);
        if (content is null) return null;
        await using var stream = content.Stream;
        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        long length = 0;
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer.AsMemory(), ct)) > 0)
            {
                hasher.AppendData(buffer, 0, n);
                length += n;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        return (Convert.ToHexString(hasher.GetHashAndReset()), length);
    }
}
