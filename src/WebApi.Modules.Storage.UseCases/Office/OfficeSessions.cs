using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Office;

/// <summary>One extension the editor opens; <see cref="CanEdit"/> when the engine can edit it, not only show it.</summary>
public sealed record OfficeExtensionDto(string Extension, bool CanEdit);

/// <summary>Whether the office editor is on, and which extensions it opens (the Explorer offers "Open" in the editor for them).</summary>
public sealed record OfficeCapabilitiesDto(bool Enabled, IReadOnlyList<OfficeExtensionDto> Extensions);

/// <summary>
/// An editing session: post <see cref="AccessToken"/> and <see cref="AccessTokenTtl"/> (its expiry, milliseconds since
/// 1970, as WOPI defines it) as a form to <see cref="EditorUrl"/>, in a frame. <see cref="Mode"/> is "view" or "edit".
/// </summary>
public sealed record OfficeSessionDto(Uri EditorUrl, string AccessToken, long AccessTokenTtl, string Mode, string FileName);

public sealed record GetOfficeCapabilitiesQuery : IQuery<Result<OfficeCapabilitiesDto>>;

public sealed class GetOfficeCapabilitiesHandler(IOfficeEngine engine, IOptions<StorageOptions> options)
    : IQueryHandler<GetOfficeCapabilitiesQuery, Result<OfficeCapabilitiesDto>>
{
    private static readonly OfficeCapabilitiesDto Off = new(false, []);

    public async ValueTask<Result<OfficeCapabilitiesDto>> Handle(GetOfficeCapabilitiesQuery query, CancellationToken ct)
    {
        if (!options.Value.Office.Enabled) return Off;
        try
        {
            var extensions = await engine.ExtensionsAsync(ct);
            return new OfficeCapabilitiesDto(true, extensions.OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => new OfficeExtensionDto(e.Key, e.Value)).ToArray());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return Off; // the editor cannot be reached: office files open as downloads until it can
        }
    }
}

/// <summary>
/// Open a file in the office editor (Read data): to edit ("edit") with Write data on it when the engine edits its type,
/// otherwise to read ("view"). The editor reads (and saves) the file through the WOPI endpoints with the token this
/// returns; the rights are evaluated again on each of its calls. <paramref name="HostOrigin"/> is the
/// origin of the page that frames the editor (<c>https://app.example.com</c>), where the editor posts its messages;
/// <paramref name="Language"/> the editor's UI language (<c>ar</c>, <c>en-US</c>).
/// </summary>
public sealed record OpenOfficeSessionCommand(Guid Id, string? HostOrigin, string? Language) : ICommand<Result<OfficeSessionDto>>;

public sealed class OpenOfficeSessionHandler(ItemAccess access, IStorageStore store, IOfficeEngine engine, IOfficeTickets tickets,
    ITenantContext tenant, StorageCaller caller, ICallerProfile profile, IOptions<StorageOptions> options)
    : ICommandHandler<OpenOfficeSessionCommand, Result<OfficeSessionDto>>
{
    public async ValueTask<Result<OfficeSessionDto>> Handle(OpenOfficeSessionCommand command, CancellationToken ct)
    {
        var settings = options.Value.Office;
        if (!settings.Enabled) return Result<OfficeSessionDto>.Unavailable("The office editor is not set up.");

        var reached = await access.ReachAsync(command.Id, StorageRights.ListFolder, ct);
        if (!reached.IsSuccess) return reached.As<OfficeSessionDto>();
        var item = reached.Value.Item;
        if (item.IsFolder) return Result<OfficeSessionDto>.Invalid(new ValidationError("A folder cannot be opened in the editor."));
        var version = item.Versions.FirstOrDefault(v => v.Number == item.CurrentVersion);
        if (version is null) return Result<OfficeSessionDto>.NotFound($"'{item.Name}' has no content.");
        var safe = await FileVersions.SafeAsync(store, item, version, ct);
        if (!safe.IsSuccess) return safe.As<OfficeSessionDto>();

        var extension = OfficeFiles.Extension(item.Name);
        var wanted = reached.Value.Has(StorageRights.CreateFiles) ? "edit" : "view";
        var action = extension is null ? null : await engine.ActionAsync(extension, wanted, ct);
        if (action is null) return Result<OfficeSessionDto>.Invalid(new ValidationError($"The editor cannot open '{item.Name}'."));
        var mode = wanted == "edit" && action.Name == "edit" ? "edit" : "view";

        var tenantId = tenant.Required.Id;
        var ticket = new OfficeTicket(tenantId, item.Id, caller.UserId, Name(profile, caller.UserId), Guid.NewGuid().ToString("N"),
            OfficeFiles.Origin(command.HostOrigin));
        var lifetime = settings.TokenLifetime;
        var token = tickets.Protect(ticket, lifetime);
        var expires = (caller.Now + lifetime).ToUnixTimeMilliseconds();
        var url = OfficeFiles.EditorUrl(action.UrlSource, tickets.WopiSource(tenantId, item.Id), command.Language);
        return new OfficeSessionDto(url, token, expires, mode, item.Name);
    }

    private static string Name(ICallerProfile profile, string userId) =>
        string.IsNullOrWhiteSpace(profile.Name) ? profile.Email ?? userId : profile.Name;
}

/// <summary>The WOPI CheckFileInfo answer (the property names are WOPI's, PascalCase; Collabora reads the extras).</summary>
public sealed record WopiFileInfo(
    string BaseFileName,
    string OwnerId,
    long Size,
    string UserId,
    string UserFriendlyName,
    string Version,
    string LastModifiedTime,
    bool UserCanWrite,
    bool UserCanNotWriteRelative,
    bool UserCanRename,
    bool ReadOnly,
    bool SupportsLocks,
    bool SupportsGetLock,
    bool SupportsUpdate,
    bool SupportsRename,
    bool SupportsDeleteFile,
    string? PostMessageOrigin,
    bool HidePrintOption,
    bool HideSaveOption,
    bool HideExportOption,
    bool DisablePrint,
    bool DisableExport,
    bool DisableCopy,
    bool EnableOwnerTermination,
    bool IsAdminUser,
    string BreadcrumbDocName);

/// <summary>WOPI CheckFileInfo: the file and what the token's user may do with it now.</summary>
public sealed record CheckFileInfoQuery(Guid Id, string? Token) : IQuery<Result<WopiFileInfo>>;

public sealed class CheckFileInfoHandler(WopiAccess wopi) : IQueryHandler<CheckFileInfoQuery, Result<WopiFileInfo>>
{
    public async ValueTask<Result<WopiFileInfo>> Handle(CheckFileInfoQuery query, CancellationToken ct)
    {
        var opened = await wopi.OpenAsync(query.Id, query.Token, ct);
        if (!opened.IsSuccess) return opened.As<WopiFileInfo>();
        var file = opened.Value;
        var (ticket, item, version) = (file.Ticket, file.Item, file.Version);
        var canWrite = file.CanWrite;
        return new WopiFileInfo(
            BaseFileName: item.Name,
            OwnerId: item.OwnerId,
            Size: version.Size,
            UserId: ticket.UserId,
            UserFriendlyName: ticket.UserName,
            Version: OfficeFiles.VersionOf(item, version),
            LastModifiedTime: OfficeFiles.Modified(version),
            UserCanWrite: canWrite,
            UserCanNotWriteRelative: !file.CanCreateBeside,
            UserCanRename: canWrite && file.CanRename,
            ReadOnly: !canWrite,
            SupportsLocks: true,
            SupportsGetLock: true,
            SupportsUpdate: true,
            SupportsRename: true,
            SupportsDeleteFile: false,
            PostMessageOrigin: ticket.HostOrigin,
            HidePrintOption: false,
            HideSaveOption: !canWrite,
            HideExportOption: false,
            DisablePrint: false,
            DisableExport: false,
            DisableCopy: false,
            EnableOwnerTermination: false,
            IsAdminUser: false,
            BreadcrumbDocName: item.Name);
    }
}

/// <summary>WOPI GetFile: the current version's bytes, for the token's user (Read data, clean).</summary>
public sealed record GetWopiFileQuery(Guid Id, string? Token) : IQuery<Result<FileContent>>;

public sealed class GetWopiFileHandler(WopiAccess wopi, IStorageStore store, IBlobStores stores) : IQueryHandler<GetWopiFileQuery, Result<FileContent>>
{
    public async ValueTask<Result<FileContent>> Handle(GetWopiFileQuery query, CancellationToken ct)
    {
        var opened = await wopi.OpenAsync(query.Id, query.Token, ct);
        if (!opened.IsSuccess) return opened.As<FileContent>();
        var (item, version) = (opened.Value.Item, opened.Value.Version);
        var safe = await FileVersions.SafeAsync(store, item, version, ct);
        if (!safe.IsSuccess) return safe.As<FileContent>();
        var content = await stores.Get(await FileVersions.LocationAsync(store, version, ct)).OpenAsync(version.BlobKey, ct);
        if (content is null) return Result<FileContent>.NotFound("The file's content is missing from storage.");
        return new FileContent(content.Stream, content.Length, item.Name, version.ContentType, version.CreatedAt, $"\"{OfficeFiles.VersionOf(item, version)}\"");
    }
}

/// <summary>
/// A file as a WOPI call sees it: the token's ticket, the file and the folders above it (<see cref="Chain"/>, the file
/// last), its current version, and the token user's rights now, on the file and on its folder.
/// </summary>
public sealed record WopiFile(OfficeTicket Ticket, IReadOnlyList<Item> Chain, FileVersion Version, StorageRights Rights, StorageRights FolderRights)
{
    public Item Item => Chain[^1];
    public Item? Parent => Chain.Count > 1 ? Chain[^2] : null;
    /// <summary>Write data: save over the file.</summary>
    public bool CanWrite => Rights.HasFlag(StorageRights.CreateFiles);
    /// <summary>The explorer's rename right: Delete on the file, or Delete children on its folder.</summary>
    public bool CanRename => Rights.HasFlag(StorageRights.Delete) || FolderRights.HasFlag(StorageRights.DeleteChildren);
    /// <summary>Create files in the file's folder (Save As).</summary>
    public bool CanCreateBeside => Parent is not null && FolderRights.HasFlag(StorageRights.CreateFiles);
}

/// <summary>
/// What every WOPI call starts with: the token's ticket (genuine, unexpired, for this file and this tenant), the file
/// (not in the recycle bin), its current version, and the token user's rights on it now. Answers 401 for a bad token
/// and 404 when the user may no longer read the file, as WOPI expects.
/// </summary>
public sealed class WopiAccess(IOfficeTickets tickets, IStorageStore store, StorageCaller caller, ITenantContext tenant)
{
    public async Task<Result<WopiFile>> OpenAsync(Guid id, string? token, CancellationToken ct)
    {
        var ticket = string.IsNullOrEmpty(token) ? null : tickets.Unprotect(token);
        if (ticket is null || ticket.ItemId != id || !string.Equals(ticket.TenantId, tenant.TenantId, StringComparison.OrdinalIgnoreCase))
            return Result.Unauthorized("The access token is invalid or has expired.");
        var chain = await store.ChainAsync(id, ct);
        if (chain is null || chain.Any(i => i.IsDeleted) || chain[^1].IsFolder) return Result.NotFound(StorageMessages.NotFound);
        var rights = await caller.RightsOfAsync(ticket.UserId, chain, ct);
        if (!rights.HasFlag(StorageRights.ListFolder)) return Result.NotFound(StorageMessages.NotFound);
        var item = chain[^1];
        var version = item.Versions.FirstOrDefault(v => v.Number == item.CurrentVersion);
        if (version is null) return Result.NotFound($"'{item.Name}' has no content.");
        if (item.IsWithdrawn(version.Number)) return Gone.Of<WopiFile>(item.Name);
        var folderRights = chain.Count > 1 ? await caller.RightsOfAsync(ticket.UserId, chain.Take(chain.Count - 1).ToArray(), ct) : StorageRights.None;
        return new WopiFile(ticket, chain, version, rights, folderRights);
    }
}

/// <summary>Small rules of the office editor: extensions, the editor's URL, the version string, the host origin.</summary>
public static partial class OfficeFiles
{
    /// <summary>The file's extension, lower case without the dot; null when it has none.</summary>
    public static string? Extension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 || dot == name.Length - 1 ? null : name[(dot + 1)..].ToLowerInvariant();
    }

    /// <summary>
    /// The page to frame: the action's urlsrc without its optional placeholders (<c>&lt;ui=UI_LLCC&amp;&gt;</c>), with
    /// WOPISrc and the UI language added.
    /// </summary>
    public static Uri EditorUrl(string urlSource, Uri wopiSource, string? language)
    {
        var url = Placeholder().Replace(urlSource, "").TrimEnd('&');
        url += url.Contains('?') ? (url.EndsWith('?') ? "" : "&") : "?";
        url += "WOPISrc=" + Uri.EscapeDataString(wopiSource.AbsoluteUri);
        if (!string.IsNullOrWhiteSpace(language) && LanguageTag().IsMatch(language))
            url += "&lang=" + Uri.EscapeDataString(language);
        return new Uri(url, UriKind.Absolute);
    }

    /// <summary>
    /// A version string that changes whenever the file's content does (WOPI's Version, and the ETag): the version's
    /// number and when its bytes were written (an autosave rewrites them in the same version).
    /// </summary>
    public static string VersionOf(Item item, FileVersion version) =>
        $"{item.Id:N}-{version.Number}-{version.CreatedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// WOPI's LastModifiedTime: when the version's bytes were written, to the millisecond (every database keeps that much,
    /// so the value read back is the value the editor was given, and its stale-save check compares equal strings).
    /// </summary>
    public static string Modified(FileVersion version) =>
        version.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The time of a save, to the whole millisecond (see <see cref="Modified"/>).</summary>
    public static DateTimeOffset Now(StorageCaller caller)
    {
        var now = caller.Now;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
    }

    /// <summary>The name without its extension.</summary>
    public static string Stem(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? name : name[..dot];
    }

    /// <summary>A valid item name (the explorer's rules), or false.</summary>
    public static bool TryName(string? value, out string name)
    {
        try { name = ItemNames.Require(value); return true; }
        catch (DomainException) { name = ""; return false; }
    }

    /// <summary>The content type of a file the editor makes (Save As, exports), by its extension.</summary>
    public static string ContentType(string name) => Extension(name) switch
    {
        "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        "doc" => "application/msword",
        "xls" => "application/vnd.ms-excel",
        "ppt" => "application/vnd.ms-powerpoint",
        "odt" => "application/vnd.oasis.opendocument.text",
        "ods" => "application/vnd.oasis.opendocument.spreadsheet",
        "odp" => "application/vnd.oasis.opendocument.presentation",
        "odg" => "application/vnd.oasis.opendocument.graphics",
        "docm" => "application/vnd.ms-word.document.macroEnabled.12",
        "dotx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.template",
        "dotm" => "application/vnd.ms-word.template.macroEnabled.12",
        "xlsm" => "application/vnd.ms-excel.sheet.macroEnabled.12",
        "xlsb" => "application/vnd.ms-excel.sheet.binary.macroEnabled.12",
        "xltx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.template",
        "xltm" => "application/vnd.ms-excel.template.macroEnabled.12",
        "pptm" => "application/vnd.ms-powerpoint.presentation.macroEnabled.12",
        "ppsx" => "application/vnd.openxmlformats-officedocument.presentationml.slideshow",
        "potx" => "application/vnd.openxmlformats-officedocument.presentationml.template",
        "potm" => "application/vnd.ms-powerpoint.template.macroEnabled.12",
        "ott" => "application/vnd.oasis.opendocument.text-template",
        "ots" => "application/vnd.oasis.opendocument.spreadsheet-template",
        "otp" => "application/vnd.oasis.opendocument.presentation-template",
        "fodt" => "application/vnd.oasis.opendocument.text-flat-xml",
        "fods" => "application/vnd.oasis.opendocument.spreadsheet-flat-xml",
        "fodp" => "application/vnd.oasis.opendocument.presentation-flat-xml",
        "tsv" => "text/tab-separated-values",
        "rtf" => "application/rtf",
        "txt" => "text/plain",
        "csv" => "text/csv",
        "pdf" => "application/pdf",
        "epub" => "application/epub+zip",
        "html" or "htm" => "text/html",
        "png" => "image/png",
        "svg" => "image/svg+xml",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// A file name from a WOPI header (X-WOPI-SuggestedTarget, -RelativeTarget, -RequestedName): UTF-7, as WOPI
    /// specifies, and percent-encoded, as some editors send it. A value that is not valid UTF-7 is taken as it is.
    /// </summary>
    public static string HeaderName(string value)
    {
        var text = FromUtf7(value);
        if (text.Contains('%'))
        {
            try { text = Uri.UnescapeDataString(text); }
            catch (UriFormatException) { /* a literal percent sign */ }
        }
        return text;
    }

    /// <summary>Decodes UTF-7 (RFC 2152): "+" starts base64 of UTF-16 code units, "-" or any other character ends it; "+-" is "+".</summary>
    public static string FromUtf7(string value)
    {
        if (!value.Contains('+')) return value;
        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '+') { text.Append(value[i]); continue; }
            var end = i + 1;
            while (end < value.Length && Base64Value(value[end]) >= 0) end++;
            var decoded = DecodeRun(value.AsSpan(i + 1, end - i - 1));
            // A run that does not decode to whole UTF-16 units is not UTF-7: keep it as it is.
            text.Append(decoded ?? (end == i + 1 ? "+" : value[i..end]));
            i = end < value.Length && value[end] == '-' && (decoded is not null || end == i + 1) ? end : end - 1;
        }
        return text.ToString();
    }

    private static string? DecodeRun(ReadOnlySpan<char> run)
    {
        if (run.IsEmpty) return null;
        var text = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var c in run)
        {
            buffer = (buffer << 6) | Base64Value(c);
            bits += 6;
            if (bits >= 16)
            {
                bits -= 16;
                text.Append((char)((buffer >> bits) & 0xFFFF));
                buffer &= (1 << bits) - 1;
            }
        }
        return text.Length > 0 && bits < 6 && buffer == 0 ? text.ToString() : null;
    }

    private static int Base64Value(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= 'a' and <= 'z' => c - 'a' + 26,
        >= '0' and <= '9' => c - '0' + 52,
        '+' => 62,
        '/' => 63,
        _ => -1,
    };

    /// <summary>An http(s) origin (scheme, host, port), or null when <paramref name="value"/> is not one.</summary>
    public static string? Origin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Placeholder();

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguageTag();
}
