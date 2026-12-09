using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace soft.square.net.Module.Storage.Places;

/// <summary>A provider refused or failed; the message is the provider's own (a problem-details "detail"), shown to the user.</summary>
public sealed class PlaceException(string message, HttpStatusCode status) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// The explorer's questions to a module that contributes a place, over the gateway (the user's token, the tenant's header):
/// <c>GET {base}/place</c>, <c>GET {base}/list</c>, <c>GET {base}/children</c>, <c>POST {base}/command</c>. JSON in the web's
/// camelCase. The provider decides what the caller may see; nothing is cached here.
/// </summary>
public sealed class PlaceApi(HttpClient http, PlaceProvider provider)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public PlaceProvider Provider => provider;

    /// <summary>The provider's place, or null when it offers none to this user (any non-success answer: not a connector, no agreement, not installed).</summary>
    public async Task<PlaceInfo?> GetPlaceAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync($"{provider.Base}/place", ct);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            return await response.Content.ReadFromJsonAsync<PlaceInfo>(Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException) { return null; }
    }

    public Task<PlaceListing> ListAsync(string? folderId, string? search, CancellationToken ct = default) =>
        GetAsync<PlaceListing>($"{provider.Base}/list?folderId={Uri.EscapeDataString(folderId ?? "")}&search={Uri.EscapeDataString(search ?? "")}", ct);

    public Task<IReadOnlyList<PlaceNode>> ChildrenAsync(string? folderId, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<PlaceNode>>($"{provider.Base}/children?folderId={Uri.EscapeDataString(folderId ?? "")}", ct);

    public async Task<PlaceCommandResult> CommandAsync(PlaceCommandRequest request, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync($"{provider.Base}/command", request, Json, ct);
        await EnsureAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<PlaceCommandResult>(Json, ct) ?? new PlaceCommandResult(null, null, null);
    }

    private async Task<T> GetAsync<T>(string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct);
        await EnsureAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new PlaceException("The place sent no answer.", response.StatusCode);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? detail = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (body.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(body);
                foreach (var name in new[] { "detail", "title" })
                    if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text) { detail = text; break; }
            }
        }
        catch (JsonException) { }
        throw new PlaceException($"{(int)response.StatusCode}: {detail ?? response.ReasonPhrase ?? "the place did not answer."}", response.StatusCode);
    }
}
