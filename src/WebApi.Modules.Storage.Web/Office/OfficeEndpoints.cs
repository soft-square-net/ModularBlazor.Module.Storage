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
/// <c>GET /wopi/{tenant}/files/{id}</c> (CheckFileInfo), <c>POST</c> on it (the X-WOPI-Override operations: locks,
/// PutRelativeFile, RenameFile), and <c>GET</c>/<c>POST /wopi/{tenant}/files/{id}/contents</c> (GetFile, PutFile).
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

        files.MapPost("", async (string tenant, Guid id, HttpContext http, CancellationToken ct) =>
                await WopiAsync(http, tenant, sender => FileOperationAsync(http, id, sender, ct), ct))
            .AllowAnonymous()
            .TenantOptional()
            .ExcludeFromDescription()
            .WithName("Storage_WopiFileOperation");

        files.MapPost("/contents", async (string tenant, Guid id, HttpContext http, CancellationToken ct) =>
                await WopiAsync(http, tenant, sender => PutFileAsync(http, id, sender, ct), ct))
            .AllowAnonymous()
            .TenantOptional()
            .ExcludeFromDescription()
            .WithName("Storage_WopiPutFile");
    }

    /// <summary>The operations WOPI posts to the file's address, by X-WOPI-Override.</summary>
    private static async Task<IResult> FileOperationAsync(HttpContext http, Guid id, ISender sender, CancellationToken ct)
    {
        var headers = http.Request.Headers;
        var token = Token(http);
        var lockId = headers["X-WOPI-Lock"].FirstOrDefault();
        switch (headers["X-WOPI-Override"].FirstOrDefault()?.ToUpperInvariant())
        {
            case "LOCK":
                var oldLock = headers["X-WOPI-OldLock"].FirstOrDefault();
                return await LockAsync(http, sender, new WopiLockCommand(id, token,
                    oldLock is null ? WopiLockOperation.Lock : WopiLockOperation.UnlockAndRelock, lockId, oldLock), ct);
            case "UNLOCK":
                return await LockAsync(http, sender, new WopiLockCommand(id, token, WopiLockOperation.Unlock, lockId), ct);
            case "REFRESH_LOCK":
                return await LockAsync(http, sender, new WopiLockCommand(id, token, WopiLockOperation.RefreshLock, lockId), ct);
            case "GET_LOCK":
                return await LockAsync(http, sender, new WopiLockCommand(id, token, WopiLockOperation.GetLock, null), ct);
            case "PUT_RELATIVE":
                return await PutRelativeAsync(http, id, sender, ct);
            case "RENAME_FILE":
                var renamed = await sender.Send(new RenameWopiFileCommand(id, token, lockId, headers["X-WOPI-RequestedName"].FirstOrDefault()), ct);
                if (!renamed.IsSuccess) return renamed.ToProblem();
                return renamed.Value.Outcome switch
                {
                    // Collabora also reads LastModifiedTime from the answer (not WOPI's, but it logs an error without it).
                    WopiRenameOutcome.Renamed => Json(new() { ["Name"] = renamed.Value.Name, ["LastModifiedTime"] = renamed.Value.LastModifiedTime }),
                    WopiRenameOutcome.Locked => LockConflict(http, renamed.Value.Lock, renamed.Value.Reason),
                    _ => WithHeader(http, "X-WOPI-InvalidFileNameError", renamed.Value.Reason, StatusCodes.Status400BadRequest),
                };
            default:
                return TypedResults.StatusCode(StatusCodes.Status501NotImplemented);
        }
    }

    private static async Task<IResult> LockAsync(HttpContext http, ISender sender, WopiLockCommand command, CancellationToken ct)
    {
        var result = await sender.Send(command, ct);
        if (!result.IsSuccess) return result.ToProblem();
        var answer = result.Value;
        if (!answer.Granted) return LockConflict(http, answer.Lock, answer.Reason);
        if (command.Operation == WopiLockOperation.GetLock) http.Response.Headers["X-WOPI-Lock"] = answer.Lock;
        return TypedResults.Ok();
    }

    /// <summary>WOPI PutFile: <c>POST .../contents</c> with X-WOPI-Override PUT and the document as the body.</summary>
    private static async Task<IResult> PutFileAsync(HttpContext http, Guid id, ISender sender, CancellationToken ct)
    {
        var headers = http.Request.Headers;
        if (!string.Equals(headers["X-WOPI-Override"].FirstOrDefault(), "PUT", StringComparison.OrdinalIgnoreCase))
            return TypedResults.StatusCode(StatusCodes.Status501NotImplemented);
        if (Body(http) is not { } length) return TypedResults.StatusCode(StatusCodes.Status411LengthRequired);
        var result = await sender.Send(new PutWopiFileCommand(id, Token(http), headers["X-WOPI-Lock"].FirstOrDefault(), http.Request.Body, length,
            Autosave: IsTrue(headers["X-COOL-WOPI-IsAutosave"].FirstOrDefault()) || IsTrue(headers["X-LOOL-WOPI-IsAutosave"].FirstOrDefault()),
            Timestamp: headers["X-COOL-WOPI-Timestamp"].FirstOrDefault() ?? headers["X-LOOL-WOPI-Timestamp"].FirstOrDefault()), ct);
        if (!result.IsSuccess) return result.ToProblem();
        var answer = result.Value;
        switch (answer.Outcome)
        {
            case WopiSaveOutcome.Saved:
                http.Response.Headers["X-WOPI-ItemVersion"] = answer.Version;
                return Json(new() { ["LastModifiedTime"] = answer.LastModifiedTime });
            case WopiSaveOutcome.LockMismatch:
                return LockConflict(http, answer.Lock, answer.Lock.Length == 0 ? "The file is not locked." : "The file is locked by another editing session.");
            case WopiSaveOutcome.Stale:
                // Collabora's "the document changed in storage": it asks the user to keep theirs or reload.
                http.Response.Headers["X-WOPI-Lock"] = answer.Lock;
                return Json(new() { ["COOLStatusCode"] = 1010 }, StatusCodes.Status409Conflict);
            default:
                return TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
    }

    /// <summary>WOPI PutRelativeFile (Save As, exports): the new file's name and its WOPI address with a token.</summary>
    private static async Task<IResult> PutRelativeAsync(HttpContext http, Guid id, ISender sender, CancellationToken ct)
    {
        var headers = http.Request.Headers;
        if (Body(http) is not { } length) return TypedResults.StatusCode(StatusCodes.Status411LengthRequired);
        var result = await sender.Send(new PutRelativeWopiFileCommand(id, Token(http), headers["X-WOPI-SuggestedTarget"].FirstOrDefault(),
            headers["X-WOPI-RelativeTarget"].FirstOrDefault(), IsTrue(headers["X-WOPI-OverwriteRelativeTarget"].FirstOrDefault()),
            http.Request.Body, length), ct);
        if (!result.IsSuccess) return result.ToProblem();
        var answer = result.Value;
        return answer.Outcome switch
        {
            WopiRelativeOutcome.Created => Json(new()
            {
                ["Name"] = answer.Name, ["Url"] = answer.Url!.AbsoluteUri, ["LastModifiedTime"] = answer.LastModifiedTime,
            }),
            WopiRelativeOutcome.NameTaken => answer.ValidTarget is { } valid
                ? WithHeader(http, "X-WOPI-ValidRelativeTarget", OfficeHeaders.ToUtf7(valid), StatusCodes.Status409Conflict)
                : TypedResults.StatusCode(StatusCodes.Status409Conflict),
            WopiRelativeOutcome.Locked => LockConflict(http, answer.Lock, answer.Reason),
            WopiRelativeOutcome.InvalidName => TypedResults.StatusCode(StatusCodes.Status400BadRequest),
            _ => TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge),
        };
    }

    /// <summary>
    /// The length of the document in the body (Content-Length, or WOPI's X-WOPI-Size); null when neither says. The body
    /// may be as large as the editor's limit (above the server's default request limit).
    /// </summary>
    private static long? Body(HttpContext http)
    {
        var length = http.Request.ContentLength
            ?? (long.TryParse(http.Request.Headers["X-WOPI-Size"].FirstOrDefault(), out var size) && size >= 0 ? size : null);
        if (length is null) return null;
        var limit = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false })
        {
            var options = http.RequestServices.GetRequiredService<IOptions<StorageOptions>>().Value;
            limit.MaxRequestBodySize = Math.Min(options.Office.MaxFileSize, options.MaxFileSize) + 1;
        }
        return length;
    }

    private static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>WOPI's lock conflict: 409 with the file's current lock ("" when it has none).</summary>
    private static IResult LockConflict(HttpContext http, string current, string? reason)
    {
        http.Response.Headers["X-WOPI-Lock"] = current;
        return WithHeader(http, "X-WOPI-LockFailureReason", reason, StatusCodes.Status409Conflict);
    }

    private static IResult WithHeader(HttpContext http, string name, string? value, int status)
    {
        if (value is not null) http.Response.Headers[name] = OfficeHeaders.Ascii(value);
        return TypedResults.StatusCode(status);
    }

    /// <summary>A small JSON answer in WOPI's own property names (a dictionary: no module type for the serializer to cache).</summary>
    private static IResult Json(Dictionary<string, object?> body, int status = StatusCodes.Status200OK) =>
        TypedResults.Json(body, new JsonSerializerOptions(), statusCode: status);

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

/// <summary>Header values for WOPI: names in UTF-7, as WOPI specifies, and plain ASCII for messages.</summary>
public static class OfficeHeaders
{
    /// <summary>
    /// UTF-7 (RFC 2152): letters, digits, space and <c>'(),-./:?!"#$%&amp;*;&lt;=&gt;@[]^_`{|}</c> as they are; any
    /// other run of characters as "+", its UTF-16 code units in base64, "-".
    /// </summary>
    public static string ToUtf7(string value)
    {
        var text = new System.Text.StringBuilder(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            if (Direct(value[i])) { text.Append(value[i++]); continue; }
            if (value[i] == '+') { text.Append("+-"); i++; continue; }
            var start = i;
            while (i < value.Length && !Direct(value[i]) && value[i] != '+') i++;
            var bytes = new byte[(i - start) * 2];
            for (var j = start; j < i; j++) { bytes[(j - start) * 2] = (byte)(value[j] >> 8); bytes[(j - start) * 2 + 1] = (byte)value[j]; }
            text.Append('+').Append(Convert.ToBase64String(bytes).TrimEnd('=')).Append('-');
        }
        return text.ToString();
    }

    private static bool Direct(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or ' '
        or '\'' or '(' or ')' or ',' or '-' or '.' or '/' or ':' or '?' or '!' or '"' or '#' or '$' or '%' or '&' or '*' or ';'
        or '<' or '=' or '>' or '@' or '[' or ']' or '^' or '_' or '`' or '{' or '|' or '}';

    /// <summary>A message as a header value: printable ASCII only (anything else becomes "?").</summary>
    public static string Ascii(string value) =>
        string.Create(value.Length, value, (span, source) =>
        {
            for (var i = 0; i < source.Length; i++) span[i] = source[i] is >= ' ' and <= '~' ? source[i] : '?';
        });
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
