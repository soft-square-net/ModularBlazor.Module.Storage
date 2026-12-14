using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.ModularBlazor.Abstractions.Lookups;
using soft.square.net.Share.All;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// "Open with": the file handlers of the platform's registry (IFileHandlers: Storage's own image editor, focal point and
/// office editor, and other modules' handlers such as Media's Describe), each a command of the explorer's menu where the
/// file's type and access list allow it; Open and Edit use the best View and Edit handler. Explorer extensions of the
/// older kind (<c>storage:file-action</c>, <c>storage:after-upload</c>) are adapted into handlers. The other extensions
/// stay as they are: rows in the details pane (the <c>file-details</c> lookup) and search buttons (<c>storage:search</c>).
/// Everything here is optional: a module that fails or is missing adds nothing.
/// </summary>
public partial class Files
{
    [Inject] private IModuleDialogs Dialogs { get; set; } = default!;
    [Inject] private ILookupService Lookups { get; set; } = default!;
    [Inject] private IServiceProvider Services { get; set; } = default!;

    private OpenWithCatalog _openWith = new(null, [], new HashSet<string>());
    private IReadOnlyList<ModuleDialogInfo> _afterUpload = [];
    private IReadOnlyList<string> _detailLookups = [];
    private IReadOnlyList<ModuleDialogInfo> _searches = [];
    /// <summary>The files the explorer lists now, by id (what "open with" needs of them: type, rights, scan).</summary>
    private readonly Dictionary<Guid, StorageFile> _listed = [];
    /// <summary>The folder the explorer listed last (null for the recycle bin and "Shared with me").</summary>
    private Guid? _listedFolder;
    /// <summary>A file a search chose: selected once its folder is listed.</summary>
    private (Guid FolderId, Guid FileId)? _selectAfterList;
    /// <summary>The files of the last upload into the open folder, and the handler the banner offers for them.</summary>
    private (OpenWithHandler Handler, List<StorageFile> Files, Guid FolderId)? _uploaded;

    /// <summary>Reads the catalog once, before the explorer is created (its menu is fixed at creation).</summary>
    private async Task LoadExtensionsAsync()
    {
        IReadOnlyList<ModuleDialogInfo> fileActions = [];
#pragma warning disable CS0618 // the older Explorer extensions, adapted until their modules register file handlers
        try { fileActions = Dialogs.FindProviders(StorageExtensions.FileAction); }
        catch (Exception) { }
        try { _afterUpload = Dialogs.FindProviders(StorageExtensions.AfterUpload); }
        catch (Exception) { _afterUpload = []; }
#pragma warning restore CS0618
        try { _searches = Dialogs.FindProviders(StorageExtensions.Search); }
        catch (Exception) { _searches = []; }
        _officeExtensions = await OfficeExtensionsAsync();
        _openWith = new OpenWithCatalog(HostFileHandlers.All(Services), fileActions, _officeExtensions);
        try
        {
            _detailLookups = (await Lookups.CatalogAsync())
                .Where(l => string.Equals(l.Name, StorageExtensions.DetailsLookup, StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Key).ToList();
        }
        catch (AccessTokenNotAvailableException) { throw; }
        catch (Exception) { _detailLookups = []; }
    }

    /// <summary>The handlers as menu entries, grouped by verb; each is hidden on the files it is not offered for.</summary>
    private IEnumerable<object> OpenWithMenuItems() => _openWith.Handlers.Select(h => (object)new
    {
        id = OpenWithCatalog.MenuId(h),
        label = Label(h),
        icon = MenuIcon(h),
        single = !h.Multiple,
    });

    /// <summary>The label in the user's language: the catalog's translation, else this module's (its own handlers).</summary>
    private string Label(OpenWithHandler handler) =>
        handler.LocalTitle is var local && local != handler.Title ? local : L[handler.Title].Value;

    /// <summary>MudTail's icon names are camelCase ("scanEye"); the catalog's are Lucide's ("scan-eye").</summary>
    internal static string MenuIcon(OpenWithHandler handler)
    {
        if (string.IsNullOrWhiteSpace(handler.Icon))
            return handler.Verb switch { OpenWithVerbs.Edit => "edit", OpenWithVerbs.Describe => "tag", _ => "eye" };
        var parts = handler.Icon.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Select((p, i) => i == 0 ? p.ToLowerInvariant() : char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
    }

    /// <summary>Every handler's menu entry, for deny lists of the bin and anything that is not a listed file.</summary>
    private string[] OpenWithIds => [.. _openWith.MenuIds, .. AllPlaceMenuIds];

    /// <summary>What the explorer knows of an item, for "open with".</summary>
    private StorageFile Remember(ItemDto item)
    {
        var file = new StorageFile(item.Id, item.Name, item.ContentType, item.Kind == ItemKind.Folder, item.Rights,
            item.Scan == ScanStatus.Clean && item.Withdrawn is null, item.Kind == ItemKind.File ? item.Size : null, item.Version, item.ParentId,
            item.Withdrawn?.Reason);
        if (!file.IsFolder) _listed[item.Id] = file;
        return file;
    }

    /// <summary>A file of the selection as the page last listed it; null when it is not listed (the bin, a stale event).</summary>
    private StorageFile? Listed(Picked item) => item.IsFolder ? null : _listed.GetValueOrDefault(item.Id);

    private async Task<object?> OpenWithCommandAsync(string command, List<Picked> items, Picked? folder)
    {
        if (_openWith.ByMenuId(command) is not { } handler) return null;
        var files = items.Select(Listed).OfType<StorageFile>().Where(f => _openWith.Offers(handler, f)).ToList();
        if (files.Count == 0 || (files.Count > 1 && !handler.Multiple)) return null;
        await OpenHandlerAsync(handler, files, folder?.Id);
        return null;
    }

    /// <summary>
    /// Opens files with a handler. A handler's dialog opens as a window that stays open on navigation, with the platform's
    /// handler parameters; the folder refreshes when it closes having changed something. An older Explorer extension opens
    /// as before, with <c>{ ids, folderId }</c>.
    /// </summary>
    private async Task OpenHandlerAsync(OpenWithHandler handler, IReadOnlyList<StorageFile> files, Guid? folderId)
    {
        Task<DialogResult> shown;
        try
        {
            if (handler.Legacy)
            {
                shown = Dialogs.ShowAsync(handler.Dialog, new
                {
                    ids = files.Select(f => f.Id.ToString()).ToArray(),
                    folderId = (folderId ?? files[0].FolderId)?.ToString(),
                });
            }
            else
            {
                var refs = files.Select(f => f.ToRef()).ToList();
                var parameters = refs.Count == 1
                    ? new OpenWithParameters(refs[0], handler.Verb)
                    : new OpenWithParameters(refs[0], handler.Verb, refs);
                var title = files.Count == 1 ? $"{Label(handler)}: {files[0].Name}" : Label(handler);
                shown = Dialogs.ShowAsync(handler.Dialog, parameters, new DialogOptions
                {
                    Title = title,
                    Window = new WindowOptions { StayOpenOnNavigation = true },
                });
            }
        }
        catch (ModuleDialogException ex)
        {
            await MudTail.ToastAsync(ex.Message, "error");
            return;
        }
        // A window may stay open for long: the explorer is not kept waiting.
        _ = RefreshWhenClosedAsync(shown);
    }

    private async Task RefreshWhenClosedAsync(Task<DialogResult> shown)
    {
        try
        {
            var result = await shown;
            if (!result.Canceled) await CallAsync("refresh");
        }
        catch (ModuleDialogException ex) { await MudTail.ToastAsync(ex.Message, "error"); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Open (View) or Edit on one file: its best handler of the verb, if any.</summary>
    private async Task<bool> OpenWithDefaultAsync(Picked item, string verb = OpenWithVerbs.View)
    {
        if (Listed(item) is not { } file || _openWith.Default(file, verb) is not { } handler) return false;
        await OpenHandlerAsync(handler, [file], _listedFolder);
        return true;
    }

    /// <summary>Remembers an upload's files so the banner can offer to describe them.</summary>
    private void OfferAfterUpload(Guid folderId, IReadOnlyList<StorageFile> uploaded)
    {
        _uploaded = _openWith.AfterUpload(uploaded, _afterUpload) is { } handler ? (handler, uploaded.ToList(), folderId) : null;
        _ = InvokeAsync(StateHasChanged);
    }

    private async Task DescribeUploadedAsync()
    {
        if (_uploaded is not { } up) return;
        _uploaded = null;
        await OpenHandlerAsync(up.Handler, up.Files, up.FolderId);
    }

    private void DismissUploaded() => _uploaded = null;

    /// <summary>Opens a search dialog; a chosen file opens its folder, selected.</summary>
    private async Task SearchAsync(ModuleDialogInfo search)
    {
        DialogResult result;
        try { result = await Dialogs.ShowAsync(search.Id, new { folderId = _listedFolder?.ToString() }); }
        catch (ModuleDialogException ex)
        {
            await MudTail.ToastAsync(ex.Message, "error");
            return;
        }
        if (result.Canceled || ChosenFile(result.Data) is not { } chosen) return;
        _selectAfterList = chosen;
        await CallAsync("navigate", chosen.FolderId.ToString());
    }

    /// <summary>A search dialog's answer <c>{ fileId, folderId }</c>, or null.</summary>
    internal static (Guid FolderId, Guid FileId)? ChosenFile(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } answer) return null;
        static Guid? Id(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var id) ? id : null;
        return Id(answer, "fileId") is { } file && Id(answer, "folderId") is { } folder ? (folder, file) : null;
    }

    /// <summary>After a folder is listed: selects the file a search chose in it.</summary>
    private async Task SelectChosenAsync(Guid? listed)
    {
        if (_selectAfterList is not { } chosen || listed != chosen.FolderId) return;
        _selectAfterList = null;
        await CallAsync("select", (object)new[] { chosen.FileId.ToString() });
    }

    /// <summary>
    /// The details-pane rows other modules give the listed files, by file id. One request per providing lookup; a lookup
    /// that fails is skipped.
    /// </summary>
    private async Task<Dictionary<Guid, List<DetailRow>>> ExtensionRowsAsync(IReadOnlyCollection<ItemDto> items)
    {
        var rows = new Dictionary<Guid, List<DetailRow>>();
        var ids = items.Where(i => i.Kind == ItemKind.File).Select(i => i.Id.ToString()).ToList();
        if (ids.Count == 0 || _detailLookups.Count == 0) return rows;
        foreach (var key in _detailLookups)
        {
            IReadOnlyList<LookupItem> resolved;
            try { resolved = await Lookups.ResolveAsync(key, ids); }
            catch (AccessTokenNotAvailableException) { throw; }
            catch (Exception) { continue; }
            foreach (var item in resolved)
            {
                if (!Guid.TryParse(item.Key, out var id)) continue;
                foreach (var row in ParseRows(item))
                {
                    if (!rows.TryGetValue(id, out var list)) rows[id] = list = [];
                    list.Add(row);
                }
            }
        }
        return rows;
    }

    /// <summary>
    /// "N files uploaded." with the plural forms of the user's language. The keys are English texts; Arabic needs four
    /// forms (one, two, 3–10, 11 and more), so 11 and more has its own key (an English text that reads the same).
    /// </summary>
    private string UploadedText(int count) => count switch
    {
        1 => L["1 file uploaded."],
        2 => L["2 files uploaded."],
        _ when count % 100 is >= 3 and <= 10 => L["{0} files uploaded.", count],
        _ => L["{0} files were uploaded.", count],
    };

    /// <summary>
    /// The rows a <c>file-details</c> lookup gives: the JSON list in the item's <c>rows</c> extra (by convention; the key
    /// is read ignoring case, since a provider's lookup columns may keep their C# names, such as <c>Rows</c>).
    /// </summary>
    internal static IEnumerable<DetailRow> ParseRows(LookupItem item)
    {
        var json = item.Extra?.FirstOrDefault(e => string.Equals(e.Key, "rows", StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<DetailRow>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r.Label) && !string.IsNullOrWhiteSpace(r.Value));
        }
        catch (JsonException) { return []; }
    }

    /// <summary>One row of the details pane.</summary>
    internal sealed record DetailRow(string Label, string Value);

    // ───────── the office editor's extensions (its handlers are offered only for what it opens now) ─────────

    private async Task<IReadOnlySet<string>> OfficeExtensionsAsync()
    {
        try
        {
            var capabilities = await Api.GetOfficeCapabilitiesAsync();
            return capabilities.Enabled
                ? capabilities.Extensions.Select(e => "." + e.Extension.TrimStart('.').ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>();
        }
        catch (Exception ex) when (ex is not AccessTokenNotAvailableException)
        {
            return new HashSet<string>(); // an older API without the editor: open files as before
        }
    }
}
