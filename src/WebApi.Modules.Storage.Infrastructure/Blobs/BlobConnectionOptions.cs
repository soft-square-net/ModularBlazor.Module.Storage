using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;

public enum BlobConnectionKind
{
    /// <summary>Amazon S3, or anything that speaks its API (MinIO, Ceph, R2, ...).</summary>
    S3,
    /// <summary>A folder (every replica must see the same one): blobs under Root/bucket/prefix.</summary>
    Local
}

/// <summary>
/// A named connection (section "Storage:Connections:{name}"). Keys and secrets belong in the host's settings, not in
/// the module's catalog record: the host override <c>Modules:Settings:storage:Storage:Connections:{name}:SecretKey</c>
/// (an environment variable, user secrets, a vault) reaches the module and is never written to modules.json.
/// </summary>
public sealed class BlobConnectionOptions
{
    public BlobConnectionKind Kind { get; set; } = BlobConnectionKind.S3;

    /// <summary>S3: the endpoint (MinIO: http://minio:9000); empty for Amazon S3 itself, which uses <see cref="Region"/>.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>S3: the region (default us-east-1; MinIO accepts any).</summary>
    public string? Region { get; set; }

    /// <summary>S3: the access key; empty uses the default AWS credentials (environment, profile, instance role).</summary>
    public string? AccessKey { get; set; }

    public string? SecretKey { get; set; }

    /// <summary>
    /// S3: how the connection proves who it is: <c>Keys</c>, <c>HostIdentity</c> (the default credentials of the server) or
    /// <c>AssumeRole</c>. Empty: <c>Keys</c> when there is an access key, else <c>HostIdentity</c>.
    /// </summary>
    public CredentialMode? CredentialMode { get; set; }

    /// <summary>S3, AssumeRole: the role to assume with the host identity, and the external id its trust policy asks for.</summary>
    public string? RoleArn { get; set; }

    public string? ExternalId { get; set; }

    /// <summary>S3: bucket in the path (http://host/bucket/key), as MinIO needs; Amazon S3 uses the host name.</summary>
    public bool ForcePathStyle { get; set; }

    /// <summary>
    /// S3: the endpoint browsers reach, when it differs from <see cref="ServiceUrl"/> (the API talks to http://minio:9000,
    /// browsers download from https://files.example.com). Download links are presigned for this one.
    /// </summary>
    public string? PublicUrl { get; set; }

    /// <summary>S3: create a missing bucket on first use (development; production buckets are made by their owner).</summary>
    public bool CreateBucket { get; set; }

    /// <summary>
    /// S3: the kind of server (AwsS3, MinIO or S3Compatible), for the tier list and the price table; empty: AwsS3 when there is no
    /// <see cref="ServiceUrl"/>, else S3Compatible. Not used to talk to the server.
    /// </summary>
    public string? Provider { get; set; }

    /// <summary>
    /// S3: the storage class new objects get (STANDARD_IA, GLACIER_IR, ...; empty: the bucket's default). GLACIER and DEEP_ARCHIVE
    /// objects must be restored before they are read: such a connection serves the Deep tier only (the placement checks refuse it
    /// for the others), and files in it are read through a restore request.
    /// </summary>
    public string? StorageClass { get; set; }

    /// <summary>Local: the folder.</summary>
    public string? Root { get; set; }
}

/// <summary>The named connections (section "Storage").</summary>
public sealed class BlobConnectionsOptions
{
    public Dictionary<string, BlobConnectionOptions> Connections { get; } = new(StringComparer.OrdinalIgnoreCase);
}
