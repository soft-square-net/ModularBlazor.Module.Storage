using System.Net;
using System.Net.Sockets;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;

/// <summary>What the guard decided about a ticket's link.</summary>
/// <param name="Problem">Why the link is refused; null when it may be used.</param>
/// <param name="Trusted">The host is one the operator named (a configured connection's endpoint, or an allowed host): it may resolve to a private address (MinIO inside the cluster). A host that was only matched by a wildcard (Amazon S3's) must resolve to public addresses.</param>
public sealed record TicketUrlDecision(string? Problem, bool Trusted)
{
    public bool Allowed => Problem is null;
}

/// <summary>
/// The SSRF guard for the link in an export ticket. A ticket is made by another tenant, so its link is untrusted input: the module
/// would fetch whatever address it names, with the module's network reach (metadata endpoints, internal services). So a link is used
/// only when it points at an endpoint an operator configured (a connection's service or public URL, or
/// <see cref="ExchangeSettings.AllowedHosts"/>), over http or https, without credentials in the address; redirects are never followed
/// (the Infrastructure adapter); and a host matched only by a wildcard (<c>*.amazonaws.com</c> for connections that have no endpoint of their own)
/// must resolve to public addresses.
/// </summary>
public static class TicketUrlRules
{
    /// <summary>
    /// Decides on a link. <paramref name="allowed"/> are the endpoints (<c>host</c> or <c>host:port</c>; <c>*.suffix</c> for a wildcard host,
    /// which never carries a port).
    /// </summary>
    public static TicketUrlDecision Decide(Uri url, IEnumerable<string> allowed)
    {
        if (!url.IsAbsoluteUri) return new("The link is not an absolute address.", false);
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) return new("Only http and https links are used.", false);
        if (url.UserInfo.Length > 0) return new("A link with a user name or password in its address is not used.", false);
        if (url.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || string.IsNullOrEmpty(url.Host)) return new("The link has no usable host.", false);

        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant().Trim('[', ']');
        foreach (var entry in allowed)
        {
            var e = entry.Trim().ToLowerInvariant();
            if (e.Length == 0) continue;
            if (e.StartsWith("*.", StringComparison.Ordinal))
            {
                // A wildcard matches subdomains only (never the bare suffix), and never an address literal.
                if (url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) continue;
                if (host.EndsWith(e[1..], StringComparison.Ordinal) && host.Length > e.Length - 1) return new(null, false);
                continue;
            }
            var (h, port) = Split(e);
            if (h != host) continue;
            if (port is not null && port != url.Port) continue;
            if (port is null && !url.IsDefaultPort) continue; // "host" alone means the scheme's own port
            return new(null, true);
        }
        return new($"The link's host '{host}' is not one of the configured storage endpoints.", false);
    }

    /// <summary>
    /// The endpoint of a connection's service or public URL as an allow-list entry; the empty URL (Amazon S3 itself) is
    /// <c>*.amazonaws.com</c>. Null for a value that is not an address.
    /// </summary>
    public static string? EntryOf(string? serviceUrl, bool awsWhenEmpty)
    {
        if (string.IsNullOrWhiteSpace(serviceUrl)) return awsWhenEmpty ? "*.amazonaws.com" : null;
        if (!Uri.TryCreate(serviceUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant().Trim('[', ']');
        if (host.Contains(':')) host = $"[{host}]";
        return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
    }

    /// <summary>Whether an address is a public one: not loopback, private, link-local, unique-local, multicast, unspecified or carrier-grade NAT.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 10
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168
                || b[0] == 169 && b[1] == 254 // link-local, the cloud metadata address
                || b[0] == 100 && b[1] is >= 64 and <= 127 // carrier-grade NAT
                || b[0] == 0
                || b[0] >= 224); // multicast, reserved, broadcast
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal) return false;
            // Teredo, 6to4 and NAT64 embed IPv4 addresses; refuse the lot rather than parse them.
            var b = address.GetAddressBytes();
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0) return false;
            if (b[0] == 0x20 && b[1] == 0x02) return false;
            if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false;
        }
        return true;
    }

    private static (string Host, int? Port) Split(string entry)
    {
        if (entry.StartsWith('['))
        {
            var close = entry.IndexOf(']');
            if (close > 0) return (entry[..(close + 1)].Trim('[', ']'), entry.Length > close + 2 && int.TryParse(entry[(close + 2)..], out var p6) ? p6 : null);
        }
        var colon = entry.LastIndexOf(':');
        return colon > 0 && int.TryParse(entry[(colon + 1)..], out var port) ? (entry[..colon], port) : (entry, null);
    }
}
