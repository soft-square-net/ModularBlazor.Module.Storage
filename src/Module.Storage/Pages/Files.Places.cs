using System.Text.Json;
using Microsoft.JSInterop;
using soft.square.net.Share.All;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.Places;
using soft.square.net.ModularBlazor.Abstractions;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// Places from other modules: a module that declares a dialog providing <c>storage:place</c> (<see cref="StorageExtensions.Place"/>)
/// and answers <c>/api/{module}/explorer/*</c> adds a place to the explorer's list, with its own rows, details and menu commands
/// (<see cref="PlaceApi"/>). Its rows are read-only here; its commands do the work. Everything is optional: a module that is
/// not installed, offers no place to this user, or fails adds nothing, and with no provider this page is as it was.
/// </summary>
public partial class Files
{
    private readonly Dictionary<string, (PlaceApi Api, PlaceInfo Info)> _providers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The provider's menu commands, as the explorer holds them (prefixed), by provider key.</summary>
    private readonly Dictionary<string, string[]> _placeMenu = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Asked once, before the explorer is created (its places and menu are fixed then).</summary>
    private async Task LoadPlacesAsync()
    {
        IReadOnlyList<ModuleDialogInfo> dialogs;
        try { dialogs = Dialogs.FindProviders(StorageExtensions.Place); }
        catch (Exception) { return; }
        var providers = dialogs.Select(d => PlaceProvider.From(d.Id)).OfType<PlaceProvider>().DistinctBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (providers.Count == 0) return;
        var http = HttpClients.CreateClient(HttpClientNames.WebApi);
        var apis = providers.Select(p => new PlaceApi(http, p)).ToList();
        var infos = await Task.WhenAll(apis.Select(a => a.GetPlaceAsync()));
        for (var i = 0; i < apis.Count; i++)
        {
            if (infos[i] is not { } info || string.IsNullOrWhiteSpace(info.Id)) continue;
            var key = apis[i].Provider.Key;
            _providers[key] = (apis[i], info);
            _placeMenu[key] = (info.MenuItems ?? []).Select(m => PlaceMapper.MenuId(key, m.Id)).ToArray();
        }
    }

    /// <summary>Storage's own menu entries for every place: the explorer's menu is one list, shown where an item's deny list lets it.</summary>
    private IEnumerable<object> PlaceMenuItems() => _providers.SelectMany(p => (p.Value.Info.MenuItems ?? []).Select(m => (object)new
    {
        id = PlaceMapper.MenuId(p.Key, m.Id),
        label = m.Label,
        icon = string.IsNullOrWhiteSpace(m.Icon) ? "eye" : m.Icon,
        single = m.Single == true,
    }));

    private IEnumerable<object> PlaceEntries() => _providers.Select(p => (object)new
    {
        id = PlaceIds.Wrap(p.Key, p.Value.Info.Id),
        name = p.Value.Info.Name,
        hasChildren = p.Value.Info.HasChildren ?? true,
        icon = string.IsNullOrWhiteSpace(p.Value.Info.Icon) ? "archive" : p.Value.Info.Icon,
    });

    /// <summary>Every provider's menu command (hidden on Storage's own rows and in its folders).</summary>
    private string[] AllPlaceMenuIds => [.. _placeMenu.Values.SelectMany(v => v)];

    /// <summary>What a provider's rows hide besides its own commands: Storage's handlers and every other provider's commands.</summary>
    private IEnumerable<string> OthersThan(string key) =>
        _openWith.MenuIds.Concat(_placeMenu.Where(p => !string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).SelectMany(p => p.Value));

    private bool IsPlace(string? id, out PlaceApi api, out string key, out string raw)
    {
        api = default!;
        key = raw = "";
        if (PlaceIds.Unwrap(id) is not { } parts || !_providers.TryGetValue(parts.Key, out var found)) return false;
        (api, key, raw) = (found.Api, parts.Key, parts.Id);
        return true;
    }

    private async Task<object> PlaceListAsync(PlaceApi api, string key, string raw, string? search)
    {
        _listedFolder = null;
        _listed.Clear();
        var listing = await api.ListAsync(raw, search);
        return PlaceMapper.Listing(key, listing, _placeMenu[key], OthersThan(key));
    }

    private async Task<object> PlaceChildrenAsync(PlaceApi api, string key, string raw) =>
        (await api.ChildrenAsync(raw)).Select(n => PlaceMapper.Node(key, n)).ToList();

    /// <summary>
    /// The provider a command is for: one named by the command itself (its menu entry) or by the first item or the open folder
    /// (the built-in open and download, "properties" excepted: the page answers that). Null: the command is Storage's.
    /// </summary>
    private (PlaceApi Api, string Key)? PlaceOfCommand(JsonElement request, string command)
    {
        if (command == "properties") return null;
        if (IsPlace(command, out var api, out var key, out _)) return (api, key);
        if (request.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (IsPlace(Text(item, "id"), out api, out key, out _)) return (api, key);
        if (request.TryGetProperty("folder", out var f) && IsPlace(Text(f, "id"), out api, out key, out _)) return (api, key);
        return null;
    }

    /// <summary>Runs a command of a provider's place (or the built-in open and download on its rows); the provider's answer decides what happens next.</summary>
    private async Task<object?> PlaceCommandAsync(PlaceApi api, string key, string command, JsonElement request)
    {
        var raw = IsPlace(command, out _, out _, out var own) ? own : command;
        var refs = new List<PlaceItemRef>();
        if (request.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (PlaceIds.Unwrap(Text(item, "id")) is { } id && string.Equals(id.Key, key, StringComparison.OrdinalIgnoreCase))
                    refs.Add(new PlaceItemRef(id.Id, Text(item, "name") ?? "", Text(item, "kind") ?? "file"));
        string? folder = request.TryGetProperty("folder", out var f) && PlaceIds.Unwrap(Text(f, "id")) is { } fid ? fid.Id : null;
        var args = request.TryGetProperty("args", out var a) ? a.Clone() : (JsonElement?)null;
        var result = await api.CommandAsync(new PlaceCommandRequest(raw, folder, refs, args));
        // The provider needs an answer from the user first (a folder, a reason): its dialog, then the same command again with the answer.
        for (var asked = 0; result.Ask is { } ask && asked < 3; asked++)
        {
            DialogResult answer;
            try { answer = await Dialogs.ShowAsync(ask.Dialog, ask.Parameters, ask.Title is null ? null : new DialogOptions { Title = ask.Title }); }
            catch (ModuleDialogException ex)
            {
                await MudTail.ToastAsync(ex.Message, "error");
                return null;
            }
            if (answer.Canceled) return null;
            result = await api.CommandAsync(new PlaceCommandRequest(raw, folder, refs, answer.Data));
        }
        // Several files: one window each (Opens, which includes the first); a provider that answers only Open gets its one window.
        var windows = result.Opens is { Count: > 0 } many ? many : result.Open is { Length: > 0 } one ? [one] : [];
        foreach (var url in windows.Where(u => u.Length > 0)) await Js.InvokeVoidAsync("open", Absolute(url), "_blank", "noopener");
        if (result.Toast is { } toast) await MudTail.ToastAsync(toast.Text, toast.Kind ?? "info");
        return result.Refresh == true ? new { refresh = true } : null;
    }

    private string Absolute(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute)) return absolute.ToString();
        var gateway = HttpClients.CreateClient(HttpClientNames.WebApi).BaseAddress;
        return gateway is null ? url : new Uri(gateway, url).ToString();
    }
}
