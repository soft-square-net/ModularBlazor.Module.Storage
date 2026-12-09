using System.Collections.Concurrent;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;

/// <summary>
/// The stores by location (<c>connection|bucket|prefix</c>; empty: the local disk of "Storage:Local"), made on first
/// use and kept, with one S3 client per connection. Shared by the whole module (one instance, so the clients are shared);
/// a request reaches it through <see cref="ScopedBlobStores"/>, which adds the tenant's own connections: a connection the
/// tenant made wins over a host connection of the same name, and has stores and clients of its own (kept until the tenant
/// changes it). Disposed with the module's container, which drops the clients.
/// </summary>
internal sealed class BlobStores(IOptions<LocalBlobOptions> local, IOptions<BlobConnectionsOptions> connections) : IBlobStores, IDisposable
{
    private readonly ConcurrentDictionary<string, IBlobStore> _stores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (AmazonS3Client Client, AmazonS3Client Presigner, Protocol Protocol)> _clients =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The store of a location on a host connection (or the local disk).</summary>
    public IBlobStore Get(string location) => Get(location, null);

    /// <summary>The store of a location; a connection <paramref name="tenant"/> made is used before a host connection of the same name.</summary>
    public IBlobStore Get(string location, ITenantConnectionSource? tenant)
    {
        location ??= "";
        if (location.Length == 0) return _stores.GetOrAdd("", _ => new FileSystemBlobStore(local.Value.ResolvedRoot));
        var (name, _, _) = BlobLocations.Parse(location);
        if (tenant?.Find(name) is { } own)
        {
            if (own.Options is null) throw new InvalidOperationException(own.Problem ?? $"The storage connection '{name}' cannot be used.");
            var scope = $"{tenant.TenantId}/{name}@{own.Stamp}";
            var key = $"{scope}#{location}";
            if (_stores.TryGetValue(key, out var known)) return known;
            Retire($"{tenant.TenantId}/{name}@", scope);
            return _stores.GetOrAdd(key, _ => Create(location, own.Options, scope));
        }
        return _stores.GetOrAdd(location, _ => Create(location, null, null));
    }

    /// <summary>Whose connection <paramref name="name"/> is for a tenant: its own (it wins), the host's, or none. The empty name and "local" are the host's disk.</summary>
    public ConnectionOrigin OriginOf(string name, ITenantConnectionSource? tenant)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Equals(BlobLocations.LocalDisk, StringComparison.OrdinalIgnoreCase)) return ConnectionOrigin.Host;
        if (tenant?.Find(name.Trim()) is not null) return ConnectionOrigin.Tenant;
        return connections.Value.Connections.ContainsKey(name.Trim()) ? ConnectionOrigin.Host : ConnectionOrigin.None;
    }

    /// <summary>The kind of provider a connection talks to (see <see cref="IBlobStores.ProviderOf"/>).</summary>
    public string ProviderOf(string name, ITenantConnectionSource? tenant)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Equals(BlobLocations.LocalDisk, StringComparison.OrdinalIgnoreCase)) return PriceProviders.Local;
        var options = tenant?.Find(name.Trim())?.Options;
        if (options is null && !connections.Value.Connections.TryGetValue(name.Trim(), out options)) return PriceProviders.S3Compatible;
        return ProviderOf(options);
    }

    /// <summary>The storage class of a connection (see <see cref="IBlobStores.StorageClassOf"/>).</summary>
    public string? StorageClassOf(string name, ITenantConnectionSource? tenant)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Equals(BlobLocations.LocalDisk, StringComparison.OrdinalIgnoreCase)) return null;
        var options = tenant?.Find(name.Trim())?.Options;
        if (options is null && !connections.Value.Connections.TryGetValue(name.Trim(), out options)) return null;
        return StorageClassOf(name, options.StorageClass);
    }

    internal static string ProviderOf(BlobConnectionOptions options)
    {
        if (options.Kind == BlobConnectionKind.Local) return PriceProviders.Local;
        if (PriceProviders.IsKnown(options.Provider)) return PriceProviders.Normalize(options.Provider);
        return string.IsNullOrWhiteSpace(options.ServiceUrl) ? PriceProviders.AwsS3 : PriceProviders.S3Compatible;
    }

    private IBlobStore Create(string location, BlobConnectionOptions? own, string? scope)
    {
        var (name, bucket, prefix) = BlobLocations.Parse(location);
        var connection = own;
        if (connection is null && !connections.Value.Connections.TryGetValue(name, out connection))
            throw new InvalidOperationException($"The storage connection '{name}' is not configured (Storage:Connections:{name}).");

        switch (connection.Kind)
        {
            case BlobConnectionKind.Local:
                if (string.IsNullOrWhiteSpace(connection.Root))
                    throw new InvalidOperationException($"The storage connection '{name}' needs a Root folder.");
                return new FileSystemBlobStore(Path.Combine([connection.Root, .. new[] { bucket, prefix }.Where(p => p.Length > 0)]));
            case BlobConnectionKind.S3:
                if (string.IsNullOrWhiteSpace(bucket)) throw new InvalidOperationException($"No bucket for the storage connection '{name}'.");
                var (client, presigner, protocol) = _clients.GetOrAdd(scope ?? name, _ => Clients(connection));
                return new S3BlobStore(client, presigner, protocol, bucket, prefix, connection.CreateBucket, StorageClassOf(name, connection.StorageClass, ProviderOf(connection)));
            default:
                throw new InvalidOperationException($"Unknown kind of storage connection '{name}'.");
        }
    }

    /// <summary>
    /// A tenant changed its connection: the stores and clients of its earlier version are dropped, and their clients disposed
    /// a little later (a request may still be using one).
    /// </summary>
    private void Retire(string family, string current)
    {
        foreach (var key in _clients.Keys.Where(k => k.StartsWith(family, StringComparison.OrdinalIgnoreCase) && !k.Equals(current, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            foreach (var store in _stores.Keys.Where(k => k.StartsWith(key + "#", StringComparison.Ordinal)).ToList()) _stores.TryRemove(store, out _);
            if (!_clients.TryRemove(key, out var old)) continue;
            _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ =>
            {
                old.Client.Dispose();
                if (!ReferenceEquals(old.Client, old.Presigner)) old.Presigner.Dispose();
            }, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// The connection's storage class, upper case (empty: the bucket's default). The provider answers for a class it does not have;
    /// tenant-owned connections are checked against the provider's tier list when they are saved (<see cref="ProviderTiers"/>).
    /// GLACIER and DEEP_ARCHIVE objects must be restored before they are read: the placement checks keep such a connection to the Deep tier.
    /// </summary>
    internal static string? StorageClassOf(string name, string? storageClass, string provider = PriceProviders.AwsS3) =>
        string.IsNullOrWhiteSpace(storageClass) ? null : storageClass.Trim().ToUpperInvariant();

    private static (AmazonS3Client, AmazonS3Client, Protocol) Clients(BlobConnectionOptions connection)
    {
        var client = Client(connection, connection.ServiceUrl);
        if (string.IsNullOrWhiteSpace(connection.PublicUrl))
            return (client, client, ProtocolOf(connection.ServiceUrl));
        // Presigning is local (no request), so a client for the public endpoint costs nothing.
        return (client, Client(connection, connection.PublicUrl), ProtocolOf(connection.PublicUrl));
    }

    internal static AmazonS3Client Client(BlobConnectionOptions connection, string? serviceUrl)
    {
        var region = string.IsNullOrWhiteSpace(connection.Region) ? "us-east-1" : connection.Region.Trim();
        var config = new AmazonS3Config
        {
            ForcePathStyle = connection.ForcePathStyle,
            // MinIO and other S3 servers do not all take the SDK's default checksums; send and check them only when required.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };
        if (string.IsNullOrWhiteSpace(serviceUrl)) config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
        else
        {
            config.ServiceURL = serviceUrl.Trim();
            config.AuthenticationRegion = region;
        }
        return Credentials(connection) is { } credentials ? new AmazonS3Client(credentials, config) : new AmazonS3Client(config);
    }

    /// <summary>
    /// The connection's credentials; null means the SDK's default chain (environment, profile, instance or task role). Keys when
    /// there is an access key (and the mode says so); <c>AssumeRole</c> assumes the role with the default chain's identity.
    /// </summary>
    internal static AWSCredentials? Credentials(BlobConnectionOptions connection)
    {
        var mode = connection.CredentialMode ?? (string.IsNullOrWhiteSpace(connection.AccessKey) ? CredentialMode.HostIdentity : CredentialMode.Keys);
        switch (mode)
        {
            case CredentialMode.Keys:
                return string.IsNullOrWhiteSpace(connection.AccessKey) ? null : new BasicAWSCredentials(connection.AccessKey, connection.SecretKey);
            case CredentialMode.AssumeRole:
                if (string.IsNullOrWhiteSpace(connection.RoleArn)) throw new InvalidOperationException("The connection assumes a role but names none.");
                var options = new AssumeRoleAWSCredentialsOptions
                {
                    ExternalId = string.IsNullOrWhiteSpace(connection.ExternalId) ? null : connection.ExternalId.Trim(),
                    DurationSeconds = 3600
                };
#pragma warning disable CS0618 // the SDK has no other way to hand AssumeRole the default chain
                return new AssumeRoleAWSCredentials(FallbackCredentialsFactory.GetCredentials(), connection.RoleArn.Trim(), "modularblazor-storage", options);
#pragma warning restore CS0618
            default:
                return null;
        }
    }

    private static Protocol ProtocolOf(string? url) =>
        url is not null && url.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS;

    public void Dispose()
    {
        foreach (var (client, presigner, _) in _clients.Values)
        {
            client.Dispose();
            if (!ReferenceEquals(client, presigner)) presigner.Dispose();
        }
        _clients.Clear();
        _stores.Clear();
    }
}

/// <summary>One request's view of <see cref="BlobStores"/>: the host's connections and the current tenant's own.</summary>
internal sealed class ScopedBlobStores(BlobStores shared, ITenantConnectionSource tenant) : IBlobStores
{
    public IBlobStore Get(string location) => shared.Get(location, tenant);

    public ConnectionOrigin OriginOf(string connection) => shared.OriginOf(connection, tenant);

    public string ProviderOf(string connection) => shared.ProviderOf(connection, tenant);

    public string? StorageClassOf(string connection) => shared.StorageClassOf(connection, tenant);
}
