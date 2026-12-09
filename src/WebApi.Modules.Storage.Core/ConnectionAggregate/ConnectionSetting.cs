using System.Text.RegularExpressions;

namespace soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;

/// <summary>The kind of server a tenant-owned connection talks to; all speak the S3 API.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ConnectionProvider>))]
public enum ConnectionProvider
{
    /// <summary>Amazon S3 (the region picks the endpoint).</summary>
    AwsS3,
    /// <summary>A MinIO server (path-style addressing, any region).</summary>
    MinIO,
    /// <summary>Any other S3-compatible service (Wasabi, R2, B2, Spaces, Ceph, ...), with its endpoint.</summary>
    S3Compatible
}

/// <summary>How the connection proves who it is to the server.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<CredentialMode>))]
public enum CredentialMode
{
    /// <summary>An access key and a secret key. The secret is kept encrypted and can never be read back.</summary>
    Keys,
    /// <summary>The identity of the server running the module (instance role, IRSA, ECS task role): nothing is stored.</summary>
    HostIdentity,
    /// <summary>The host identity assumes a role (<see cref="ConnectionSetting.RoleArn"/>, optional external id): nothing secret is stored.</summary>
    AssumeRole
}

/// <summary>
/// A blob connection owned by a tenant, made on the Storage connections page (not in the host's settings). It has the same
/// name space as the host's connections (<c>Storage:Connections:{name}</c>) and wins over a host connection of the same
/// name, for this tenant only. The secret key is <em>write-only</em>: <see cref="SecretRef"/> is what
/// <c>ISecretVault</c> returned (the key encrypted for this tenant and connection, or a reference into a vault), never the
/// key itself, and nothing in the module returns the plain value to a caller. Every other field is plain data.
/// </summary>
public sealed partial class ConnectionSetting : AggregateRoot<Guid>, ITenantOwned
{
    public const int NameLength = 40;
    public const int UrlLength = 300;
    public const int RegionLength = 40;
    public const int AccessKeyLength = 128;
    public const int SecretRefLength = 2000;
    public const int RoleArnLength = 2048;
    public const int ExternalIdLength = 1224;
    public const int StorageClassLength = 30;
    public const int UserIdLength = 128;

    private ConnectionSetting() { } // EF Core

    public string TenantId { get; set; } = "";
    public string Name { get; private set; } = "";
    public ConnectionProvider Provider { get; private set; }
    public string? ServiceUrl { get; private set; }
    public string? Region { get; private set; }
    public bool ForcePathStyle { get; private set; }
    public string? PublicUrl { get; private set; }
    public string? StorageClass { get; private set; }
    public CredentialMode Mode { get; private set; }

    /// <summary>The access key id (not a secret; shown masked). Only with <see cref="CredentialMode.Keys"/>.</summary>
    public string? AccessKey { get; private set; }

    /// <summary>The secret key as <c>ISecretVault</c> keeps it (ciphertext or vault reference). Never the key. Only with <see cref="CredentialMode.Keys"/>.</summary>
    public string? SecretRef { get; private set; }

    /// <summary>Only with <see cref="CredentialMode.AssumeRole"/>: the role to assume.</summary>
    public string? RoleArn { get; private set; }

    /// <summary>Only with <see cref="CredentialMode.AssumeRole"/>: the external id the role's trust policy asks for (not a secret).</summary>
    public string? ExternalId { get; private set; }

    /// <summary>Counts the keys saved; part of what the module caches a client for.</summary>
    public int KeyVersion { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    /// <summary>When the keys were last replaced (null: never, the keys given at creation are still there).</summary>
    public DateTimeOffset? RotatedAt { get; private set; }

    public bool HasSecret => !string.IsNullOrEmpty(SecretRef);

    /// <summary>The connection names the host reserves.</summary>
    public static bool IsReserved(string name) => name.Equals("local", StringComparison.OrdinalIgnoreCase);

    /// <summary>A connection name: lower-case letters, digits and hyphens, 2 to 40 characters (it is part of blob locations, which use '|').</summary>
    public static string? NameProblem(string? name)
    {
        var n = name?.Trim() ?? "";
        if (n.Length is < 2 or > NameLength) return $"A connection name has 2 to {NameLength} characters.";
        if (!NamePattern().IsMatch(n)) return "A connection name has lower-case letters, digits and hyphens, and starts and ends with a letter or a digit.";
        if (IsReserved(n)) return "'local' is the module's own disk: choose another name.";
        return null;
    }

    public static ConnectionSetting Create(string name, ConnectionProvider provider, string? serviceUrl, string? region, bool forcePathStyle,
        string? publicUrl, string? storageClass, CredentialMode mode, string? accessKey, string? roleArn, string? externalId, string by, DateTimeOffset now)
    {
        if (NameProblem(name) is { } problem) throw new DomainException(problem);
        var connection = new ConnectionSetting { Id = Guid.CreateVersion7(now), Name = name.Trim(), CreatedAt = now, CreatedBy = By(by) };
        connection.Apply(provider, serviceUrl, region, forcePathStyle, publicUrl, storageClass, mode, accessKey, roleArn, externalId, by, now);
        return connection;
    }

    /// <summary>
    /// Changes everything but the secret key and the name. A mode other than Keys removes the stored key (the caller
    /// forgets <see cref="SecretRef"/> in the vault first); changing to Keys needs <see cref="SetKeys"/> next.
    /// </summary>
    public void Apply(ConnectionProvider provider, string? serviceUrl, string? region, bool forcePathStyle, string? publicUrl, string? storageClass,
        CredentialMode mode, string? accessKey, string? roleArn, string? externalId, string by, DateTimeOffset now)
    {
        var url = Text(serviceUrl, UrlLength, "endpoint");
        if (url is not null && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0))
            throw new DomainException("The endpoint is an http:// or https:// address without a user name or password.");
        var pub = Text(publicUrl, UrlLength, "public address");
        if (pub is not null && !(Uri.TryCreate(pub, UriKind.Absolute, out var pubUri) && pubUri.Scheme is "http" or "https" && pubUri.UserInfo.Length == 0))
            throw new DomainException("The public address is an http:// or https:// address without a user name or password.");
        if (provider != ConnectionProvider.AwsS3 && url is null) throw new DomainException("This kind of server needs its endpoint address.");
        var cls = Text(storageClass, StorageClassLength, "storage class")?.ToUpperInvariant();
        // GLACIER and DEEP_ARCHIVE objects must be restored before they are read: such a connection serves the Deep tier only (the
        // placement checks say so). Amazon S3 and MinIO refuse a class they do not have.
        if (cls is not null && Core.CostAggregate.ProviderTiers.Problem(provider.ToString(), Core.BlobAggregate.StorageTier.Deep, cls) is { } classProblem)
            throw new DomainException(classProblem);
        if (mode == CredentialMode.AssumeRole && provider != ConnectionProvider.AwsS3) throw new DomainException("Assuming a role is for Amazon S3.");
        if (mode == CredentialMode.HostIdentity && provider != ConnectionProvider.AwsS3) throw new DomainException("The server's own identity is for Amazon S3.");

        var key = Text(accessKey, AccessKeyLength, "access key");
        var role = Text(roleArn, RoleArnLength, "role");
        if (mode == CredentialMode.AssumeRole && (role is null || !RoleArnPattern().IsMatch(role)))
            throw new DomainException("A role is named by its ARN: arn:aws:iam::<account>:role/<name>.");
        if (mode == CredentialMode.Keys && key is null) throw new DomainException("Keys need an access key.");

        Provider = provider;
        ServiceUrl = url;
        Region = Text(region, RegionLength, "region");
        ForcePathStyle = provider == ConnectionProvider.MinIO || forcePathStyle;
        PublicUrl = pub;
        StorageClass = cls;
        Mode = mode;
        AccessKey = mode == CredentialMode.Keys ? key : null;
        RoleArn = mode == CredentialMode.AssumeRole ? role : null;
        ExternalId = mode == CredentialMode.AssumeRole ? Text(externalId, ExternalIdLength, "external id") : null;
        if (mode != CredentialMode.Keys) SecretRef = null;
        UpdatedAt = now;
        UpdatedBy = By(by);
    }

    /// <summary>Saves new keys: the access key and the reference the vault gave for the new secret. <paramref name="rotation"/>: they replace earlier keys.</summary>
    public void SetKeys(string accessKey, string secretRef, bool rotation, string by, DateTimeOffset now)
    {
        if (Mode != CredentialMode.Keys) throw new DomainException("This connection does not use keys.");
        var key = Text(accessKey, AccessKeyLength, "access key") ?? throw new DomainException("Keys need an access key.");
        if (string.IsNullOrEmpty(secretRef) || secretRef.Length > SecretRefLength) throw new DomainException("The secret key could not be kept.");
        AccessKey = key;
        SecretRef = secretRef;
        KeyVersion++;
        if (rotation) RotatedAt = now;
        UpdatedAt = now;
        UpdatedBy = By(by);
    }

    /// <summary>What a cached client is valid for: it changes with every save.</summary>
    public string Stamp => $"{UpdatedAt.UtcTicks}.{KeyVersion}";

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

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*[a-z0-9]$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^arn:aws[a-z-]*:iam::\d{12}:role/[\w+=,.@/-]+$")]
    private static partial Regex RoleArnPattern();
}
