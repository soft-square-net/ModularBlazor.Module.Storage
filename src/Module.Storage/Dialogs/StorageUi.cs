using System.Text.Json;
using Microsoft.Extensions.Localization;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>What the Files page and Storage's dialogs share: the API, its short-lived links, and how its errors read.</summary>
internal static class StorageUi
{
    /// <summary>Storage routes (/api/storage/...) reach the pool that runs the module through the gateway.</summary>
    public static StorageClient Api(IHttpClientFactory clients) => new(clients.CreateClient(HttpClientNames.WebApi));

    /// <summary>A short-lived link to the file (a version of it), absolute.</summary>
    public static async Task<string> LinkAsync(IHttpClientFactory clients, Guid id, bool inline, int? version = null)
    {
        var link = await Api(clients).GetDownloadLinkAsync(id, version, inline: inline);
        return Absolute(link.Url, clients.CreateClient(HttpClientNames.WebApi).BaseAddress);
    }

    /// <summary>
    /// The link as text, still percent-encoded. Never <c>Uri.ToString()</c>: it decodes <c>%22</c> and <c>%20</c>, and a
    /// presigned S3 link (its file name is in the query) then breaks a CSS <c>url("…")</c>, as in the crop previews.
    /// </summary>
    internal static string Absolute(Uri url, Uri? gateway)
    {
        if (url.IsAbsoluteUri) return url.AbsoluteUri;
        return gateway is null ? url.OriginalString : new Uri(gateway, url).AbsoluteUri;
    }

    /// <summary>An API failure in the user's words.</summary>
    public static string Describe(Exception ex, IStringLocalizer l) => ex switch
    {
        StorageApiException { StatusCode: 400 } api when Mentions(api, "tenant") =>
            l["400: no tenant. Files belong to a tenant: sign in to one (your organisation) to use them."],
        StorageApiException { StatusCode: 401 } => l["401: the gateway did not accept the access token. Sign in again."],
        StorageApiException { StatusCode: 403 } api => $"403: {ProblemDetail(api) ?? l["you do not have access to this."]}",
        StorageApiException { StatusCode: 404 } api => $"404: {ProblemDetail(api) ?? l["not found, or not visible to you."]}",
        StorageApiException { StatusCode: 409 } api => $"409: {ProblemDetail(api) ?? l["someone changed it meanwhile. Refresh and try again."]}",
        StorageApiException api => $"{api.StatusCode}: {ProblemDetail(api) ?? FirstLine(api.Response) ?? FirstLine(api.Message)}",
        HttpRequestException http => l["The gateway is not reachable ({0}).", http.Message],
        _ => ex.Message,
    };

    /// <summary>The "detail" (else "title") of a problem-details response body, if it is one.</summary>
    private static string? ProblemDetail(StorageApiException api)
    {
        if (string.IsNullOrWhiteSpace(api.Response) || !api.Response.TrimStart().StartsWith('{')) return null;
        try
        {
            using var json = JsonDocument.Parse(api.Response);
            foreach (var name in new[] { "detail", "title" })
                if (json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                    return text;
        }
        catch (JsonException) { }
        return null;
    }

    private static bool Mentions(StorageApiException api, string word) =>
        (api.Response ?? "").Contains(word, StringComparison.OrdinalIgnoreCase);

    private static string? FirstLine(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Split('\n', 2)[0].Trim();
}
