using System.Text.RegularExpressions;
using soft.square.net.WebApi.Contracts.Security;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;

/// <summary>Where a tenant-owned connection's secret key is kept: <c>ISecretVault</c>, for this purpose, tenant and connection.</summary>
public static class ConnectionSecrets
{
    public const string Purpose = "soft.square.net.Storage.ConnectionSecrets.v1";

    public static SecretScope ScopeOf(string tenantId, Guid connectionId) => new(Purpose, tenantId, connectionId.ToString("N"));
}

/// <summary>
/// Forgets what the module remembers of a tenant's own connections (their clients), after a change. Other replicas notice
/// within <see cref="MaxStaleness"/>.
/// </summary>
public interface IConnectionCache
{
    public static readonly TimeSpan MaxStaleness = TimeSpan.FromSeconds(30);

    void Invalidate(string tenantId);
}

/// <summary>Takes what a server's message may echo (a key id, a secret, a signature) out of text that is shown or logged.</summary>
public static partial class SecretRedactor
{
    public const string Mask = "[hidden]";

    /// <summary>
    /// <paramref name="text"/> without the given secrets (and access keys), and without anything that looks like an AWS key id,
    /// a signature or an authorization header.
    /// </summary>
    public static string Redact(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var result = text;
        foreach (var secret in secrets)
            if (!string.IsNullOrWhiteSpace(secret) && secret.Trim().Length >= 3)
                result = result.Replace(secret.Trim(), Mask, StringComparison.Ordinal);
        result = KeyId().Replace(result, Mask);
        result = Assignment().Replace(result, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{Mask}");
        return result;
    }

    [GeneratedRegex(@"\b(?:AKIA|ASIA|AIDA|AROA)[0-9A-Z]{12,}\b")]
    private static partial Regex KeyId();

    [GeneratedRegex(@"(?i)\b((?:secret[-_ ]?(?:access[-_ ]?)?key|signature|x-amz-signature|x-amz-credential|authorization|x-amz-security-token|session[-_ ]?token)\b[""']?\s*[:=]\s*[""']?)([^\s&,;""']+)")]
    private static partial Regex Assignment();
}
