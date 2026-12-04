using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.Share.All;
using soft.square.net.ModularBlazor.Abstractions.Lookups;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// Other modules' additions to the explorer (<see cref="StorageExtensions"/>): menu commands for files, a banner after
/// an upload, rows in the details pane, and a search button. Everything here is optional: a module that fails or is missing adds nothing.
/// </summary>
public partial class Files
{
    /// <summary>Menu ids of extension commands start with this; the rest is the dialog id.</summary>
    private const string ExtensionPrefix = "ext:";

    [Inject] private IModuleDialogs Dialogs { get; set; } = default!;
    [Inject] private ILookupService Lookups { get; set; } = default!;

    private IReadOnlyList<ModuleDialogInfo> _fileActions = [];
    private IReadOnlyList<string> _detailLookups = [];
    private IReadOnlyList<ModuleDialogInfo> _searches = [];
    /// <summary>The folder the explorer listed last (null for the recycle bin and "Shared with me").</summary>
    private Guid? _listedFolder;
    /// <summary>A file a search chose: selected once its folder is listed.</summary>
    private (Guid FolderId, Guid FileId)? _selectAfterList;
    /// <summary>The files of the last upload into the open folder, offered to an after-upload dialog.</summary>
    private (string DialogId, string Title, List<Guid> Ids, Guid FolderId)? _uploaded;

    /// <summary>Reads the catalog once, before the explorer is created (its menu is fixed at creation).</summary>
    private async Task LoadExtensionsAsync()
    {
        try { _fileActions = Dialogs.FindProviders(StorageExtensions.FileAction); }
        catch (Exception) { _fileActions = []; }
        try { _searches = Dialogs.FindProviders(StorageExtensions.Search); }
        catch (Exception) { _searches = []; }
        try
        {
            _detailLookups = (await Lookups.CatalogAsync())
                .Where(l => string.Equals(l.Name, StorageExtensions.DetailsLookup, StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Key).ToList();
        }
        catch (AccessTokenNotAvailableException) { throw; }
        catch (Exception) { _detailLookups = []; }
    }

    private IEnumerable<object> ExtensionMenuItems() => _fileActions.Select(a => (object)new
    {
        id = ExtensionPrefix + a.Id,
        label = a.Title ?? a.Id,
        icon = "tag",
    });

    /// <summary>The extension commands, for deny lists of folders, the bin and anything that is not a readable file.</summary>
    private string[] ExtensionIds => [.. _fileActions.Select(a => ExtensionPrefix + a.Id)];

    private async Task<object?> ExtensionCommandAsync(string command, List<Picked> items, Picked? folder)
    {
        var dialogId = command[ExtensionPrefix.Length..];
        var files = items.Where(i => !i.IsFolder).Select(i => i.Id).ToList();
        if (files.Count == 0) return null;
        return await OpenFileActionAsync(dialogId, files, folder?.Id) ? new { refresh = true } : null;
    }

    private async Task<bool> OpenFileActionAsync(string dialogId, List<Guid> files, Guid? folderId)
    {
        try
        {
            var result = await Dialogs.ShowAsync(dialogId, new
            {
                ids = files.Select(f => f.ToString()).ToArray(),
                folderId = folderId?.ToString(),
            });
            return !result.Canceled;
        }
        catch (ModuleDialogException ex)
        {
            await MudTail.ToastAsync(ex.Message, "error");
            return false;
        }
    }

    /// <summary>Remembers an upload's files so the banner can offer the after-upload dialog.</summary>
    private void OfferAfterUpload(Guid folderId, IEnumerable<string> uploaded)
    {
        var ids = uploaded.Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        ModuleDialogInfo? dialog = null;
        try { dialog = Dialogs.FindProviders(StorageExtensions.AfterUpload).FirstOrDefault(); }
        catch (Exception) { }
        _uploaded = dialog is null || ids.Count == 0 ? null : (dialog.Id, dialog.Title ?? dialog.Id, ids, folderId);
        _ = InvokeAsync(StateHasChanged);
    }

    private async Task DescribeUploadedAsync()
    {
        if (_uploaded is not { } up) return;
        _uploaded = null;
        if (await OpenFileActionAsync(up.DialogId, up.Ids, up.FolderId)) await CallAsync("refresh");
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

    internal static IEnumerable<DetailRow> ParseRows(LookupItem item)
    {
        if (item.Extra is null || !item.Extra.TryGetValue("rows", out var json) || string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<DetailRow>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r.Label) && !string.IsNullOrWhiteSpace(r.Value));
        }
        catch (JsonException) { return []; }
    }

    /// <summary>One row of the details pane.</summary>
    internal sealed record DetailRow(string Label, string Value);
}
