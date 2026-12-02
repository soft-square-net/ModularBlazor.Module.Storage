using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Office;

/// <summary>A WOPI proof key from discovery: an RSA public key as base64 modulus and exponent.</summary>
public sealed record WopiProofKey(string Modulus, string Exponent)
{
    public RSAParameters Parameters => new() { Modulus = Convert.FromBase64String(Modulus), Exponent = Convert.FromBase64String(Exponent) };
}

/// <summary>
/// An engine's WOPI discovery (<c>GET /hosting/discovery</c>): the actions per extension (each with the page that runs
/// it) and the proof keys, current and previous.
/// </summary>
public sealed record WopiDiscovery(IReadOnlyDictionary<string, IReadOnlyList<OfficeAction>> Actions, WopiProofKey? Current, WopiProofKey? Old)
{
    /// <summary>Reads the discovery XML. Actions without an extension (by MIME type, capabilities) are left out.</summary>
    public static WopiDiscovery Parse(string xml)
    {
        var document = XDocument.Parse(xml);
        var actions = document.Descendants("action")
            .Select(a => new OfficeAction(
                ((string?)a.Attribute("name") ?? "").Trim().ToLowerInvariant(),
                ((string?)a.Attribute("ext") ?? "").Trim().TrimStart('.').ToLowerInvariant(),
                ((string?)a.Attribute("urlsrc") ?? "").Trim()))
            .Where(a => a.Name.Length > 0 && a.Extension.Length > 0 && Uri.IsWellFormedUriString(StripPlaceholders(a.UrlSource), UriKind.Absolute))
            .GroupBy(a => a.Extension, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<OfficeAction>)g.ToArray(), StringComparer.Ordinal);
        var proof = document.Descendants("proof-key").FirstOrDefault();
        return new WopiDiscovery(actions, Key(proof, "modulus", "exponent"), Key(proof, "oldmodulus", "oldexponent"));
    }

    /// <summary>The extensions, and whether each has an "edit" action.</summary>
    public IReadOnlyDictionary<string, bool> Extensions =>
        Actions.ToDictionary(e => e.Key, e => e.Value.Any(a => a.Name == "edit"), StringComparer.Ordinal);

    /// <summary>The action named <paramref name="preferred"/> for the extension, else "edit", else "view", else the first one.</summary>
    public OfficeAction? Action(string extension, string preferred)
    {
        if (!Actions.TryGetValue(extension.TrimStart('.').ToLowerInvariant(), out var list) || list.Count == 0) return null;
        return list.FirstOrDefault(a => a.Name == preferred)
            ?? list.FirstOrDefault(a => a.Name == "edit")
            ?? list.FirstOrDefault(a => a.Name == "view")
            ?? list[0];
    }

    private static WopiProofKey? Key(XElement? proof, string modulus, string exponent)
    {
        var m = (string?)proof?.Attribute(modulus);
        var e = (string?)proof?.Attribute(exponent);
        return string.IsNullOrWhiteSpace(m) || string.IsNullOrWhiteSpace(e) ? null : new WopiProofKey(m.Trim(), e.Trim());
    }

    private static string StripPlaceholders(string url) => System.Text.RegularExpressions.Regex.Replace(url, "<[^>]*>", "");
}

/// <summary>
/// The WOPI proof check (Microsoft's "Verifying that requests originate from Office for the web", which Collabora
/// follows): the engine signs, with SHA-256 and PKCS#1 v1.5, the access token, the URL it called in upper case and
/// X-WOPI-TimeStamp, each preceded by its length (4 bytes, big-endian; the timestamp is 8 bytes, big-endian). A request
/// is genuine when X-WOPI-Proof holds with the current key, X-WOPI-ProofOld with the current key, or X-WOPI-Proof with
/// the old key (keys rotate).
/// </summary>
public static class WopiProofVerifier
{
    public static byte[] SignedBytes(string accessToken, string url, long timestamp)
    {
        var token = Encoding.UTF8.GetBytes(accessToken);
        var address = Encoding.UTF8.GetBytes(url.ToUpperInvariant());
        var buffer = new byte[4 + token.Length + 4 + address.Length + 4 + 8];
        var at = 0;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(at), token.Length); at += 4;
        token.CopyTo(buffer, at); at += token.Length;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(at), address.Length); at += 4;
        address.CopyTo(buffer, at); at += address.Length;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(at), 8); at += 4;
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(at), timestamp);
        return buffer;
    }

    public static bool Verify(WopiProof proof, WopiProofKey? current, WopiProofKey? old)
    {
        if (current is null) return false;
        var data = SignedBytes(proof.AccessToken, proof.Url, proof.Timestamp);
        return Holds(data, proof.Proof, current) || Holds(data, proof.ProofOld, current) || old is not null && Holds(data, proof.Proof, old);
    }

    private static bool Holds(byte[] data, string? signature, WopiProofKey key)
    {
        if (string.IsNullOrWhiteSpace(signature)) return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(signature); }
        catch (FormatException) { return false; }
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportParameters(key.Parameters);
            return rsa.VerifyData(data, bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException) { return false; }
        catch (FormatException) { return false; }
    }
}
