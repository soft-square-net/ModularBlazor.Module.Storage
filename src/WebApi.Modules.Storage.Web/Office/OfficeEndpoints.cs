using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;
using soft.square.net.WebApi.Modules.Storage.Web.Items;

namespace soft.square.net.WebApi.Modules.Storage.Web.Office;

public sealed record OpenOfficeSessionRequest(string? HostOrigin, string? Language);

/// <summary>
/// The office editor. Signed-in users ask for an editing session (<c>POST /items/{id}/office-session</c>); the editor
/// (Collabora Online) then calls the WOPI endpoints itself, server to server, with the session's access token:
/// <c>/wopi/{tenant}/files/{id}</c> (CheckFileInfo) and <c>/wopi/{tenant}/files/{id}/contents</c> (GetFile). Phase 1 is
/// read-only: no PutFile, no locks.
/// </summary>
public static class OfficeEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/office/capabilities", async (ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetOfficeCapabilitiesQuery(), ct)).ToOkResult())
            .WithName("Storage_GetOfficeCapabilities")
            .WithSummary("Whether the office editor is on, and the extensions it opens (and which of them it can edit).");

        app.MapPost("/items/{id:guid}/office-session", async (Guid id, OpenOfficeSessionRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new OpenOfficeSessionCommand(id, request.HostOrigin, request.Language), ct)).ToOkResult())
            .WithName("Storage_OpenOfficeSession")
            .WithSummary("Open a file in the office editor (Read data): the editor's address and a WOPI access token to post to it in a frame.");
    }

    /// <summary>
    /// The WOPI host: anonymous to the platform's sign-in (the editor has no user token), the access token and the
    /// engine's signature are the authorization. The tenant is in the path; a tenant named by the request must be the same.
    /// </summary>
    public static void MapWopi(IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/wopi/{tenant}/files/{id:guid}");

        files.MapGet("", async (string tenant, Guid id, HttpContext http, CancellationToken ct) =>
                await WopiAsync(http, tenant, async sender =>
                {
                    var info = await sender.Send(new CheckFileInfoQuery(id, Token(http)), ct);
                    if (!info.IsSuccess) return info.ToProblem();
                    // WOPI's property names are PascalCase: options of this request only (nothing cached across unloads).
                    return TypedResults.Json(info.Value, new JsonSerializerOptions());
                }, ct))
            .AllowAnonymous()
            .TenantOptional()
            .ExcludeFromDescription()
            .WithName("Storage_WopiCheckFileInfo");

        files.MapGet("/contents", async (string tenant, Guid id, HttpContext http, CancellationToken ct) =>
                await WopiAsync(http, tenant, async sender =>
                {
                    var file = await sender.Send(new GetWopiFileQuery(id, Token(http)), ct);
                    if (!file.IsSuccess) return file.ToProblem();
                    var content = file.Value;
                    http.Response.Headers["X-WOPI-ItemVersion"] = content.ETag.Trim('"');
                    http.Response.Headers.CacheControl = "private, no-store";
                    return Files.Send(http.Response, content.Stream, content.ContentType, content.FileName, inline: false, content.LastModified, content.ETag);
                }, ct))
            .AllowAnonymous()
            .TenantOptional()
            .ExcludeFromDescription()
            .WithName("Storage_WopiGetFile");
    }

    private static string? Token(HttpContext http) => http.Request.Query["access_token"].FirstOrDefault();

    /// <summary>Checks the engine's signature, then runs the call in a scope of the path's tenant.</summary>
    private static async Task<IResult> WopiAsync(HttpContext http, string tenant, Func<ISender, Task<IResult>> run, CancellationToken ct)
    {
        http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        // WOPI asks for 500 when the proof fails.
        if (!await ProofHoldsAsync(http, ct)) return TypedResults.Problem("The request is not signed by the office editor.", statusCode: StatusCodes.Status500InternalServerError);
        return await PublicScope.InTenantAsync(http, tenant, run);
    }

    /// <summary>
    /// WOPI proof keys: the editor signs the access token, the URL it called and a timestamp with its private key; only
    /// it can, so a leaked token alone opens nothing. WOPI asks for 500 when the proof fails.
    /// </summary>
    private static async Task<bool> ProofHoldsAsync(HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        var settings = services.GetRequiredService<IOptions<StorageOptions>>().Value.Office;
        if (!settings.Enabled) return false;
        if (!settings.VerifyProof) return true;
        var headers = http.Request.Headers;
        if (!long.TryParse(headers["X-WOPI-TimeStamp"].FirstOrDefault(), out var timestamp)
            || !WopiProofs.IsFresh(timestamp, services.GetRequiredService<TimeProvider>().GetUtcNow(), settings.ProofMaxAge))
            return false;
        var token = Token(http);
        if (string.IsNullOrEmpty(token)) return false;
        var tickets = (OfficeTickets)services.GetRequiredService<IOfficeTickets>();
        var url = WopiProofs.CalledUrl(tickets.WopiBase(), (http.Request.PathBase + http.Request.Path).ToUriComponent(), http.Request.QueryString.Value);
        if (url is null) return false;
        var proof = new WopiProof(token, url, timestamp, headers["X-WOPI-Proof"].FirstOrDefault(), headers["X-WOPI-ProofOld"].FirstOrDefault());
        try { return await services.GetRequiredService<IOfficeEngine>().VerifyProofAsync(proof, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return false; }
    }
}

/// <summary>The parts of a WOPI proof check that need no engine.</summary>
public static class WopiProofs
{
    /// <summary>X-WOPI-TimeStamp is a .NET DateTime's ticks (UTC); a call older than <paramref name="maxAge"/> is refused.</summary>
    public static bool IsFresh(long ticks, DateTimeOffset now, TimeSpan maxAge)
    {
        if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks) return false;
        var age = now.UtcDateTime - new DateTime(ticks, DateTimeKind.Utc);
        return age <= maxAge && age >= -TimeSpan.FromMinutes(5); // a little clock skew the other way
    }

    /// <summary>
    /// The URL the editor called, as it signed it: the WOPI base the editor was given, then the path from
    /// <c>/wopi/</c> on (whatever prefix the gateway or the host put before it here) and the query as sent. Null when the
    /// path is not a WOPI path.
    /// </summary>
    public static string? CalledUrl(string wopiBase, string path, string? query)
    {
        var at = path.IndexOf("/wopi/", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        return wopiBase.TrimEnd('/') + "/api/storage" + path[at..] + (query ?? "");
    }
}
