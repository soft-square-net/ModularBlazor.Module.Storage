using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

namespace soft.square.net.WebApi.Modules.Storage.Web.Extensions;

/// <summary>
/// Module-signed download links: the ticket as JSON, protected with ASP.NET Core Data Protection (time-limited; the
/// replicas share the keys), in the path of the anonymous endpoint <c>GET /api/storage/links/{token}</c>.
/// </summary>
internal sealed class DownloadTickets(IDataProtectionProvider protection, LinkGenerator links, IHttpContextAccessor http,
    IOptions<StorageOptions> options) : IDownloadTickets
{
    public const string RouteName = "Storage_OpenLink";

    private readonly ITimeLimitedDataProtector _protector =
        protection.CreateProtector("soft.square.net.storage.download-links.v1").ToTimeLimitedDataProtector();

    public Uri Link(DownloadTicket ticket, TimeSpan lifetime)
    {
        if (PublicBase(ticket.TenantId) is not { } address)
            return new(Make(ticket, lifetime, (context, values) => links.GetUriByName(context, RouteName, values)), UriKind.Absolute);
        // The configured address stands for everything in front of the module's routes, so the request's own PathBase is left out.
        var path = Make(ticket, lifetime, (context, values) => links.GetPathByName(context, RouteName, values, pathBase: PathString.Empty));
        return new(address + path, UriKind.Absolute);
    }

    public Uri LinkPath(DownloadTicket ticket, TimeSpan lifetime) =>
        new(Make(ticket, lifetime, (context, values) => links.GetPathByName(context, RouteName, values)), UriKind.Relative);

    private string Make(DownloadTicket ticket, TimeSpan lifetime, Func<HttpContext, object, string?> address)
    {
        var token = _protector.Protect(JsonSerializer.Serialize(ticket), lifetime);
        var context = http.HttpContext ?? throw new InvalidOperationException("Download links are made during a request.");
        return address(context, new { token }) ?? throw new InvalidOperationException($"The route {RouteName} is not mapped.");
    }

    /// <summary><see cref="StorageOptions.PublicBaseUrl"/> for a tenant, without a trailing slash; null when it is not set.</summary>
    private string? PublicBase(string tenantId)
    {
        var setting = options.Value.PublicBaseUrl?.Trim();
        if (string.IsNullOrEmpty(setting)) return null;
        var value = setting.Replace(StorageOptions.TenantPlaceholder, Uri.EscapeDataString(tenantId), StringComparison.OrdinalIgnoreCase);
        if (value.IndexOfAny(['{', '}', '?', '#']) >= 0
            || !Uri.TryCreate(value, UriKind.Absolute, out var address)
            || address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps
            || address.UserInfo.Length > 0)
            throw new InvalidOperationException($"The setting Storage:PublicBaseUrl ('{setting}') must be an absolute http or https address, " +
                $"without a query, fragment or user name; its only placeholder is {StorageOptions.TenantPlaceholder}.");
        return address.AbsoluteUri.TrimEnd('/');
    }

    public DownloadTicket? Unprotect(string token)
    {
        try { return JsonSerializer.Deserialize<DownloadTicket>(_protector.Unprotect(token)); }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
        catch (FormatException) { return null; }
    }
}
