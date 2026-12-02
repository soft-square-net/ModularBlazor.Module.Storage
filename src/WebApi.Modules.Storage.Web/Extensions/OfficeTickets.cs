using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;

namespace soft.square.net.WebApi.Modules.Storage.Web.Extensions;

/// <summary>
/// WOPI access tokens: the ticket as JSON, protected with ASP.NET Core Data Protection (time-limited; the replicas share
/// the keys), under a purpose of their own, so a download link's token never opens the editor and the reverse.
/// </summary>
internal sealed class OfficeTickets(IDataProtectionProvider protection, IHttpContextAccessor http, IOptions<StorageOptions> options) : IOfficeTickets
{
    private readonly ITimeLimitedDataProtector _protector =
        protection.CreateProtector("soft.square.net.storage.wopi.v1").ToTimeLimitedDataProtector();

    public string Protect(OfficeTicket ticket, TimeSpan lifetime) => _protector.Protect(JsonSerializer.Serialize(ticket), lifetime);

    public OfficeTicket? Unprotect(string token)
    {
        try { return JsonSerializer.Deserialize<OfficeTicket>(_protector.Unprotect(token)); }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
        catch (FormatException) { return null; }
    }

    public Uri WopiSource(string tenantId, Guid itemId) =>
        new($"{WopiBase()}{WopiPaths.Prefix}/{Uri.EscapeDataString(tenantId)}/files/{itemId:D}", UriKind.Absolute);

    /// <summary>
    /// What stands in front of <c>/api/storage</c> for the editor: <see cref="OfficeSettings.WopiBaseUrl"/>, else the
    /// scheme and host of the current request (the lab, where the editor reaches the gateway on the same address).
    /// </summary>
    public string WopiBase()
    {
        var setting = options.Value.Office.WopiBaseUrl?.Trim();
        if (!string.IsNullOrEmpty(setting))
        {
            if (!Uri.TryCreate(setting, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps
                || address.Query.Length > 0 || address.Fragment.Length > 0 || address.UserInfo.Length > 0)
                throw new InvalidOperationException($"The setting Storage:Office:WopiBaseUrl ('{setting}') must be an absolute http or https address without a query, fragment or user name.");
            return address.AbsoluteUri.TrimEnd('/');
        }
        var request = (http.HttpContext ?? throw new InvalidOperationException("WOPI addresses are made during a request.")).Request;
        return $"{request.Scheme}://{request.Host.ToUriComponent()}";
    }
}

/// <summary>Where the WOPI endpoints live, under the module's <c>/api/storage</c>.</summary>
internal static class WopiPaths
{
    public const string Prefix = "/api/storage/wopi";
}
