using System.Text.RegularExpressions;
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
/// Open a file in the office editor (Read data). Phase 1: always read-only ("view"), whatever the caller's rights; the
/// editor reads the file through the WOPI endpoints with the token this returns. <paramref name="HostOrigin"/> is the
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
        const string mode = "view"; // phase 1: read-only; editing (PutFile, locks) comes with phase 2
        var action = extension is null ? null : await engine.ActionAsync(extension, mode, ct);
        if (action is null) return Result<OfficeSessionDto>.Invalid(new ValidationError($"The editor cannot open '{item.Name}'."));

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
        var (ticket, item, version, _) = opened.Value;
        return new WopiFileInfo(
            BaseFileName: item.Name,
            OwnerId: item.OwnerId,
            Size: version.Size,
            UserId: ticket.UserId,
            UserFriendlyName: ticket.UserName,
            Version: OfficeFiles.VersionOf(item, version),
            LastModifiedTime: version.CreatedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            UserCanWrite: false, // phase 1: read-only
            UserCanNotWriteRelative: true,
            UserCanRename: false,
            ReadOnly: true,
            SupportsLocks: false,
            SupportsGetLock: false,
            SupportsUpdate: false,
            SupportsRename: false,
            SupportsDeleteFile: false,
            PostMessageOrigin: ticket.HostOrigin,
            HidePrintOption: false,
            HideSaveOption: true,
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
        var (_, item, version, _) = opened.Value;
        var safe = await FileVersions.SafeAsync(store, item, version, ct);
        if (!safe.IsSuccess) return safe.As<FileContent>();
        var content = await stores.Get(await FileVersions.LocationAsync(store, version, ct)).OpenAsync(version.BlobKey, ct);
        if (content is null) return Result<FileContent>.NotFound("The file's content is missing from storage.");
        return new FileContent(content.Stream, content.Length, item.Name, version.ContentType, version.CreatedAt, $"\"{OfficeFiles.VersionOf(item, version)}\"");
    }
}

/// <summary>
/// What every WOPI call starts with: the token's ticket (genuine, unexpired, for this file and this tenant), the file
/// (not in the recycle bin), its current version, and the token user's rights on it now. Answers 401 for a bad token
/// and 404 when the user may no longer read the file, as WOPI expects.
/// </summary>
public sealed class WopiAccess(IOfficeTickets tickets, IStorageStore store, StorageCaller caller, ITenantContext tenant)
{
    public async Task<Result<(OfficeTicket Ticket, Item Item, FileVersion Version, StorageRights Rights)>> OpenAsync(Guid id, string? token, CancellationToken ct)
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
        return (ticket, item, version, rights);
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

    /// <summary>A version string that changes whenever the file's content does (WOPI's Version, and the ETag).</summary>
    public static string VersionOf(Item item, FileVersion version) => $"{item.Id:N}-{version.Number}";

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
