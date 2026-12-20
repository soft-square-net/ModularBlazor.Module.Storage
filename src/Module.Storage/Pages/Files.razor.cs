using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.Documents;
using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.ModularBlazor.Abstractions.MudTail;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// The bridge between MudTail's explorer and the Storage API. The explorer raises OnMudEvent("request",
/// { requestId, kind, ... }) for everything it needs; each is answered with handle.resolve(requestId, value). Commands
/// that fail are reported with a toast and answered <c>false</c> (no refresh). Rights become deny lists: an item's
/// refuses commands on it, the open folder's refuses what would change the folder.
/// </summary>
public partial class Files : ComponentBase, IAsyncDisposable
{
    private const string PinnedKey = "storage.explorer.pinned";
    /// <summary>The recycle bin's place id (not a folder: the API's GET /recycle-bin).</summary>
    private const string BinId = "recycle-bin";
    /// <summary>"Shared with me": items others shared with the caller by name (GET /shared-with-me).</summary>
    private const string SharedId = "shared-with-me";
    /// <summary>The bin's own commands (hidden in the live tree), and the commands that make no sense in the bin.</summary>
    private static readonly string[] BinOnly = ["restore", "emptyBin"];
    private static readonly string[] NotInBin = ["open", "download", "rename", "cut", "copy", "moveTo", "copyTo", "share", "edit", "security", "versions", "pin", "openTab"];

    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private MudTailRuntime MudTail { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;

    /// <summary>The folder to open first (else the user's home folder).</summary>
    [SupplyParameterFromQuery(Name = "folder")] public Guid? StartFolder { get; set; }

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());

    private ElementReference _host;
    private IJSObjectReference? _explorer;
    // The explorer asks its first questions (places, the start folder) while create() runs, before the handle is here.
    private readonly TaskCompletionSource<IJSObjectReference> _created = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DotNetObjectReference<Files>? _self;
    private Roots? _roots;
    private bool _loading = true;
    private string? _error;
    private bool _disposed;

    /// <summary>Storage routes (/api/storage/...) reach the pool that runs the module through the gateway.</summary>
    private StorageClient Api => StorageUi.Api(HttpClients);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            if (Picking is not null) await Js.InvokeVoidAsync("storagePicker.opened");
            var runtime = await MudTail.GetAsync();
            if (runtime is null)
            {
                _error = L["The explorer needs the MudTail runtime (UI.MudTail), which is not active."];
                return;
            }

            _roots = await Api.GetRootsAsync();
            await LoadExtensionsAsync();
            await LoadPlacesAsync();
            _self = DotNetObjectReference.Create(this);
            var options = new
            {
                // In the picker the page's address belongs to the caller: the start folder is the picker's.
                start = ((Picking is null ? StartFolder : Picking.Start) ?? _roots.Home.Id).ToString(),
                pinned = await PinnedAsync(),
                view = "details",
                preview = true,
                renameInPlace = true,
                // The address bar is editable only when .NET answers "resolvePath" (typing a path, Enter).
                resolvePath = true,
                // Shown where the deny lists allow them (MudTail hides an entry that an item's or the folder's list names).
                menuItems = new object[]
                {
                    new { id = "restore", label = L["Restore"].Value, icon = "undo" },
                    new { id = "versions", label = L["Previous versions"].Value, icon = "clock", single = true },
                    new { id = "emptyBin", label = L["Empty recycle bin"].Value, icon = "delete" },
                }.Concat(OpenWithMenuItems()).Concat(PlaceMenuItems()).ToArray(),
                newItems = NewDocumentMenuItems().ToArray(),
            };
            _explorer = await runtime.InvokeAsync<IJSObjectReference>("create", "explorer", _host, options, _self);
            _created.TrySetResult(_explorer);
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            _error = Describe(ex);
        }
        finally
        {
            _created.TrySetCanceled();
            _loading = false;
            StateHasChanged();
        }
    }

    /// <summary>Events of the explorer: questions ("request") and what the user did (navigate, pinned, ...).</summary>
    [JSInvokable]
    public Task OnMudEvent(string name, JsonElement payload)
    {
        switch (name)
        {
            case "request":
                // Answered on its own: the explorer may ask again (another folder) before this one is answered.
                _ = AnswerAsync(payload.GetProperty("requestId").GetInt32(), payload.GetProperty("kind").GetString() ?? "", payload.Clone());
                break;
            case "selection":
                SelectionChanged(payload.Clone());
                break;
            case "navigate": // raised once the folder is on screen
                if (payload.TryGetProperty("location", out var location)) _ = ReselectAsync(Text(location, "id"));
                break;
            case "pinned":
                _ = SavePinnedAsync(payload.GetRawText());
                break;
        }
        return Task.CompletedTask;
    }

    private async Task AnswerAsync(int requestId, string kind, JsonElement request)
    {
        object? value;
        try
        {
            value = kind switch
            {
                "places" => Places(),
                "list" => await ListAsync(request),
                "children" => await ChildrenAsync(request),
                "resolvePath" => await ResolvePathAsync(Text(request, "text") ?? ""),
                "rename" => await RenameAsync(request),
                "preview" => await PreviewAsync(request),
                "command" => await CommandAsync(request),
                _ => null,
            };
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
            return;
        }
        catch (Exception ex)
        {
            var message = Describe(ex);
            // A folder that cannot be listed (no rights, gone): the explorer shows the message in its own panel.
            if (kind is "list" or "children")
            {
                await CallAsync("reject", requestId, message);
                return;
            }
            if (kind == "command") await MudTail.ToastAsync(message, "error");
            await CallAsync("resolve", requestId, kind == "command" ? false : null);
            return;
        }
        if (kind == "list") RememberChosen(Text(request, "folderId"));
        await CallAsync("resolve", requestId, value);
        if (kind == "list") await SelectChosenAsync(Id(request, "folderId"));
    }

    // ───────── questions ─────────

    private object[] Places() =>
    [
        new { id = _roots!.Home.Id.ToString(), name = L["My files"].Value, hasChildren = _roots.Home.HasSubfolders, icon = "home" },
        new { id = _roots.Files.Id.ToString(), name = L["Files"].Value, hasChildren = true, icon = "drive" },
        new { id = SharedId, name = L["Shared with me"].Value, hasChildren = false, icon = "share" },
        .. PlaceEntries(),
        new { id = BinId, name = L["Recycle bin"].Value, hasChildren = false, icon = "delete" },
    ];

    private async Task<object> ListAsync(JsonElement request)
    {
        if (IsPlace(Text(request, "folderId"), out var place, out var key, out var raw)) return await PlaceListAsync(place, key, raw, Text(request, "search")?.Trim());
        _listedFolder = null;
        if (Text(request, "folderId") == BinId) return await BinAsync(Text(request, "search")?.Trim());
        if (Text(request, "folderId") == SharedId) return await SharedWithMeAsync(Text(request, "search")?.Trim());
        var id = Id(request, "folderId") ?? throw new InvalidOperationException(L["This place has no files."]);
        _listedFolder = id;
        _listed.Clear();
        LoadQuota(id);
        var view = await Api.ListFolderAsync(id);
        var search = Text(request, "search")?.Trim();
        var items = string.IsNullOrEmpty(search)
            ? view.Items
            : view.Items.Where(i => i.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToList();
        var inPublicFolder = view.PublicFolderId is not null;
        Offer(Text(request, "folderId")!, items, inPublicFolder, !string.IsNullOrEmpty(search));
        var extra = await ExtensionRowsAsync(items);
        return new
        {
            folder = ToFolder(view.Folder),
            path = view.Path.Select(c => new { id = c.Id.ToString(), name = CrumbName(c) }),
            items = items.Select(i => ToItem(i, view.Folder.Rights, extra.GetValueOrDefault(i.Id), inPublicFolder)).ToList(),
        };
    }

    /// <summary>The recycle bin as a folder: what the caller deleted, "Date modified" being when it was deleted.</summary>
    private async Task<object> BinAsync(string? search)
    {
        var bin = await Api.GetRecycleBinAsync();
        var name = L["Recycle bin"].Value;
        return new
        {
            folder = new { id = BinId, name, kind = "folder", @virtual = true, deny = new[] { "newFolder", "upload", "paste", "moveTo", "copyTo" }.Concat(BlankDocuments.MenuIds).Concat(OpenWithIds).ToArray() },
            path = new[] { new { id = BinId, name } },
            items = bin.Where(d => string.IsNullOrEmpty(search) || d.Item.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))
                .Select(d => new
                {
                    id = d.Item.Id.ToString(),
                    name = d.Item.Name,
                    kind = d.Item.Kind == ItemKind.Folder ? "folder" : "file",
                    modified = d.DeletedAt,
                    created = d.Item.CreatedAt,
                    size = d.Item.Kind == ItemKind.File ? d.Item.Size : (long?)null,
                    contentType = d.Item.ContentType,
                    origin = string.Join(" › ", d.OriginalPath.Select(CrumbName)),
                    deny = NotInBin.Concat(OpenWithIds).ToArray(),
                }),
        };
    }

    /// <summary>"Shared with me" as a folder: what others shared with the caller; each item keeps its own rights.</summary>
    private async Task<object> SharedWithMeAsync(string? search)
    {
        var shared = await Api.GetSharedWithMeAsync();
        _listed.Clear();
        var name = L["Shared with me"].Value;
        var matches = shared.Where(s => string.IsNullOrEmpty(search) || s.Item.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            .Select(s => s.Item).ToList();
        Offer(SharedId, matches, inPublicFolder: false, !string.IsNullOrEmpty(search));
        return new
        {
            folder = new { id = SharedId, name, kind = "folder", @virtual = true, deny = new[] { "newFolder", "upload", "paste", "moveTo", "copyTo", "restore", "emptyBin" }.Concat(BlankDocuments.MenuIds).ToArray() },
            path = new[] { new { id = SharedId, name } },
            items = matches.Select(i => ToItem(i, 0, null, inPublicFolder: false)).ToList(),
        };
    }

    private async Task<object> ChildrenAsync(JsonElement request)
    {
        if (IsPlace(Text(request, "folderId"), out var place, out var key, out var raw)) return await PlaceChildrenAsync(place, key, raw);
        var id = Id(request, "folderId");
        if (id is null) return Array.Empty<object>();
        var view = await Api.ListFolderAsync(id.Value);
        return view.Items.Where(i => i.Kind == ItemKind.Folder)
            .Select(i => new { id = i.Id.ToString(), name = i.Name, hasChildren = i.HasSubfolders });
    }

    /// <summary>
    /// A path typed in the address bar ("Files\Reports\2026", "Users\My files\Photos", "My files/Photos", a folder id): the folder's id, or
    /// null (the explorer stays where it is) after a toast saying the path was not found. The first name is a top
    /// place as the tree shows it (also its English name); each next one a folder inside, matched without case.
    /// </summary>
    private async Task<string?> ResolvePathAsync(string text)
    {
        var parts = text.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        try
        {
            var id = await WalkAsync(parts);
            if (id is not null) return id;
        }
        catch (AccessTokenNotAvailableException) { throw; }
        catch (Exception) { } // a folder on the way that cannot be listed: not found, as Windows says
        await MudTail.ToastAsync(L["Cannot find \"{0}\". Check the spelling and try again.", text.Trim()].Value, "error");
        return null;
    }

    private async Task<string?> WalkAsync(string[] parts)
    {
        if (parts.Length == 0 || _roots is null) return null;
        bool Is(string name, string english) =>
            string.Equals(name, L[english].Value, StringComparison.CurrentCultureIgnoreCase)
            || string.Equals(name, english, StringComparison.OrdinalIgnoreCase);

        var first = parts[0];
        if (parts.Length == 1 && Is(first, "Shared with me")) return SharedId;
        if (parts.Length == 1 && Is(first, "Recycle bin")) return BinId;

        Guid folder;
        if (Is(first, "Files")) folder = _roots.Files.Id;
        else if (Is(first, "My files")) folder = _roots.Home.Id;
        else if (Is(first, "Users"))
        {
            // The homes' top folder (a path the address bar shows for a home: Users\My files\...): above the home.
            var home = await Api.ListFolderAsync(_roots.Home.Id);
            if (home.Path.FirstOrDefault(c => c.Role == FolderRole.Homes) is not { } users) return null;
            folder = users.Id;
        }
        else if (Guid.TryParse(first, out var id)) folder = id;
        else return null;

        var view = await Api.ListFolderAsync(folder); // also checks that a typed id is a folder the user can open
        foreach (var name in parts.Skip(1))
        {
            var next = view.Items.FirstOrDefault(i => i.Kind == ItemKind.Folder
                && (string.Equals(DisplayName(i.Id, i.Role, i.Name), name, StringComparison.CurrentCultureIgnoreCase)
                    || string.Equals(i.Name, name, StringComparison.CurrentCultureIgnoreCase)));
            if (next is null) return null;
            view = await Api.ListFolderAsync(next.Id);
        }
        return view.Folder.Id.ToString();
    }

    /// <summary>In-place rename: true, or the reason the explorer shows under the name.</summary>
    private async Task<object> RenameAsync(JsonElement request)
    {
        var item = Picked.From(request.GetProperty("item"));
        var name = Text(request, "name")?.Trim() ?? "";
        if (item is null || name.Length == 0) return L["Type a name."].Value;
        try
        {
            await Api.RenameItemAsync(item.Id, new RenameRequest { Name = name, Version = item.Version });
            return true;
        }
        catch (StorageApiException ex)
        {
            return Describe(ex);
        }
    }

    /// <summary>The details pane's preview: a short-lived inline link, for images only.</summary>
    private async Task<string?> PreviewAsync(JsonElement request)
    {
        var item = Picked.From(request.GetProperty("item"));
        if (item is null || item.IsFolder || item.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) return null;
        return await LinkAsync(item.Id, inline: true);
    }

    // ───────── commands ─────────

    private async Task<object?> CommandAsync(JsonElement request)
    {
        var command = Text(request, "command") ?? "";
        if (PlaceOfCommand(request, command) is { } provider) return await PlaceCommandAsync(provider.Api, provider.Key, command, request);
        var items = request.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(Picked.From).OfType<Picked>().ToList()
            : [];
        var folder = request.TryGetProperty("folder", out var f) ? Picked.From(f) : null;
        var inBin = request.TryGetProperty("folder", out var bf) && Text(bf, "id") == BinId;
        var permanent = request.TryGetProperty("permanent", out var pf) && pf.ValueKind == JsonValueKind.True;
        var target = request.TryGetProperty("target", out var t) ? Picked.From(t) : null;

        switch (command)
        {
            case "newFolder":
            {
                if (folder is null) return false;
                var created = await Api.CreateFolderAsync(new CreateFolderCommand
                {
                    ParentId = folder.Id, Name = Text(request, "name") ?? L["New folder"], NumberIfTaken = true,
                });
                return new { refresh = true, select = new[] { created.Id.ToString() } };
            }
            case var created when BlankDocuments.Kinds.FirstOrDefault(k => k.MenuId == created) is { } kind:
                return folder is null ? false : await NewDocumentAsync(kind, folder.Id);
            case "paste":
                if (folder is null) return false;
                return await TransferAsync(items, folder.Id, copy: Text(request, "mode") != "cut");
            case "moveTo":
            case "copyTo":
                if (target is null) return false;
                return await TransferAsync(items, target.Id, copy: command == "copyTo");
            case "delete":
                return inBin || permanent ? await DeletePermanentlyAsync(items, inBin) : await DeleteAsync(items);
            case "restore":
                return await RestoreAsync(items);
            case "emptyBin":
                return await EmptyBinAsync(inBin);
            case "versions":
                if (items is [{ IsFolder: false } file]) await ShowVersionsAsync(file);
                return null;
            case "upload":
                if (folder is null || !request.TryGetProperty("files", out var files)) return false;
                return await UploadAsync(folder.Id, files);
            case "open":
                // In the picker, opening a file that can be chosen chooses it, as in a Windows file dialog.
                if (items is [{ IsFolder: false } pick] && Picking?.Open(pick.Id) == true) return null;
                // One file with a View handler (a document: the office editor): there. Anything else in a new tab, as before.
                if (items is [{ IsFolder: false } single] && await OpenWithDefaultAsync(single)) return null;
                await OpenFilesAsync(items, inline: true);
                return null;
            case "download":
                await OpenFilesAsync(items, inline: false);
                return null;
            case "properties":
                await CallAsync("toggleDetails", true);
                return null;
            case "share":
                if (items is [var one]) await ShowShareAsync(one);
                return null;
            case "security":
                if (items is [var only]) await ShowSecurityAsync(only);
                else if (items.Count == 0 && folder is not null) await ShowSecurityAsync(folder);
                return null;
            case "edit":
                // The best Edit handler (an image: Storage's image editor, unless a module offers a better one).
                if (items is [{ IsFolder: false } image] && !await OpenWithDefaultAsync(image, OpenWithVerbs.Edit))
                    await MudTail.ToastAsync(L["Only JPEG, PNG and WebP images can be edited."], "info");
                return null;
            case var handler when handler.StartsWith(OpenWithCatalog.MenuPrefix, StringComparison.Ordinal):
                return await OpenWithCommandAsync(handler, items, folder);
            default:
                await MudTail.ToastAsync(L["This command is not available yet."], "info");
                return null;
        }
    }

    private async Task<object> TransferAsync(List<Picked> items, Guid targetId, bool copy)
    {
        if (items.Count == 0) return false;
        var ids = items.Select(i => i.Id).ToList();
        var result = copy
            ? await Api.CopyItemsAsync(new CopyItemsCommand { Ids = ids, TargetFolderId = targetId })
            : await Api.MoveItemsAsync(new MoveItemsCommand { Ids = ids, TargetFolderId = targetId });
        await ReportFailuresAsync(result, items);
        if (items.Any(i => i.IsFolder)) await CallAsync("refreshTree", targetId.ToString());
        return new { refresh = true, select = copy ? result.Done.Select(d => d.Id.ToString()).ToArray() : null };
    }

    private async Task<object> DeleteAsync(List<Picked> items)
    {
        if (items.Count == 0) return false;
        var result = await Api.DeleteItemsAsync(new DeleteItemsCommand { Ids = items.Select(i => i.Id).ToList() });
        await ReportFailuresAsync(result, items);
        return new { refresh = true };
    }

    /// <summary>Shift+Delete, or Delete in the recycle bin: asks first, as Windows does.</summary>
    private async Task<object> DeletePermanentlyAsync(List<Picked> items, bool inBin)
    {
        if (items.Count == 0) return false;
        var question = items.Count == 1
            ? L["Are you sure you want to permanently delete \"{0}\"?", items[0].Name].Value
            : L["Are you sure you want to permanently delete these {0} items?", items.Count].Value;
        if (!await ConfirmAsync(question, L["Delete"].Value)) return false;
        var ids = items.Select(i => i.Id).ToList();
        var result = inBin
            ? await Api.PurgeItemsAsync(new PurgeItemsCommand { Ids = ids })
            : await Api.DeleteItemsAsync(new DeleteItemsCommand { Ids = ids, Permanent = true });
        await ReportFailuresAsync(result, items);
        return new { refresh = true };
    }

    private async Task<object> RestoreAsync(List<Picked> items)
    {
        if (items.Count == 0) return false;
        var result = await Api.RestoreItemsAsync(new RestoreItemsCommand { Ids = items.Select(i => i.Id).ToList() });
        await ReportFailuresAsync(result, items);
        if (result.Done.Count > 0)
        {
            await MudTail.ToastAsync(result.Done.Count == 1
                ? L["\"{0}\" was restored to where it was.", result.Done[0].Name].Value
                : L["{0} items were restored to where they were.", result.Done.Count].Value, "success");
            if (result.Done.Any(d => d.Kind == ItemKind.Folder))
                foreach (var place in new[] { _roots!.Home.Id, _roots.Files.Id }) await CallAsync("refreshTree", place.ToString());
        }
        return new { refresh = true };
    }

    private async Task<object> EmptyBinAsync(bool inBin)
    {
        if (!await ConfirmAsync(L["Are you sure you want to permanently delete everything in the recycle bin?"].Value, L["Empty recycle bin"].Value))
            return false;
        var result = await Api.PurgeItemsAsync(new PurgeItemsCommand { Ids = [] });
        await ReportFailuresAsync(result, []);
        return new { refresh = inBin };
    }

    private async Task ReportFailuresAsync(BatchResult result, List<Picked> items)
    {
        foreach (var failure in result.Failed)
        {
            var name = items.FirstOrDefault(i => i.Id == failure.Id)?.Name ?? failure.Id.ToString();
            await MudTail.ToastAsync($"{name}: {failure.Reason}", "error");
        }
    }

    /// <summary>Opens (inline) or downloads each selected file in a new window, with a short-lived link.</summary>
    private async Task OpenFilesAsync(List<Picked> items, bool inline)
    {
        var files = items.Where(i => !i.IsFolder).ToList();
        if (files.Count < items.Count) await MudTail.ToastAsync(L["Folders cannot be downloaded yet: select the files in them."], "info");
        foreach (var file in files)
            await Js.InvokeVoidAsync("open", await LinkAsync(file.Id, inline), "_blank", "noopener");
    }

    private Task<string> LinkAsync(Guid id, bool inline) => StorageUi.LinkAsync(HttpClients, id, inline);

    // ───────── dialogs: confirm, previous versions ─────────

    private sealed record Confirmation(string Question, string Action, TaskCompletionSource<bool> Answer);
    private Confirmation? _confirm;

    /// <summary>Asks a yes/no question in a modal; true when the user picks <paramref name="action"/>.</summary>
    private Task<bool> ConfirmAsync(string question, string action)
    {
        _confirm?.Answer.TrySetResult(false);
        _confirm = new Confirmation(question, action, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        StateHasChanged();
        return _confirm.Answer.Task;
    }

    private void Answer(bool yes)
    {
        var confirm = _confirm;
        _confirm = null;
        confirm?.Answer.TrySetResult(yes);
    }

    private Picked? _versionsOf;
    private IReadOnlyList<VersionDto> _versions = [];
    private IReadOnlyDictionary<int, FileTierDto> _tiers = new Dictionary<int, FileTierDto>();
    private IReadOnlyList<HoldDto> _holds = [];
    private IReadOnlyList<RestoreDto> _restores = [];
    private bool _versionsBusy;

    /// <summary>Opens "Previous versions" for a file: every kept version, newest first; open, restore or delete one.</summary>
    private async Task ShowVersionsAsync(Picked file)
    {
        _versionsOf = file;
        _versions = [];
        _tiers = new Dictionary<int, FileTierDto>();
        _holds = [];
        StateHasChanged();
        await VersionsDoAsync(() => Api.GetItemAsync(file.Id));
    }

    /// <summary>Where each version's bytes are kept and who holds the file: shown in "Previous versions"; nothing when the server has no answer.</summary>
    private async Task LoadLifecycleAsync(Guid id)
    {
        try
        {
            _tiers = (await Api.GetFileTiersAsync(id)).ToDictionary(t => t.Version);
            _holds = [.. await Api.GetHoldsAsync(id)];
            _restores = [.. (await Api.GetRestoresAsync(all: false, activeOnly: true)).Where(r => r.ItemId == id)];
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            _tiers = new Dictionary<int, FileTierDto>();
            _holds = [];
            _restores = [];
        }
    }

    /// <summary>A Deep-tier version whose bytes cannot be read until a restore is ready (a restored copy can be read until its date).</summary>
    private bool NeedsRestore(int version) =>
        _tiers.TryGetValue(version, out var t) && t.RestoreRequired == true && !(t.RestoredUntil is { } until && until > DateTimeOffset.UtcNow);

    /// <summary>Where this version's restore stands, for the line under its tier.</summary>
    private string? RestoreText(int version)
    {
        if (_restores.Where(r => r.Version == version).OrderByDescending(r => r.RequestedAt).FirstOrDefault() is { } r)
            return r.Status switch
            {
                RestoreStatus.Ready => L["Restored copy available until {0}", (r.AvailableUntil ?? DateTimeOffset.UtcNow).ToLocalTime().ToString("g")].Value,
                RestoreStatus.InProgress => L["Restoring… you will be told when it is ready."].Value,
                RestoreStatus.Requested => L["Restore requested."].Value,
                _ => null,
            };
        return _tiers.TryGetValue(version, out var t) && t.RestoreRequired == true
            ? t.RestoredUntil is { } until && until > DateTimeOffset.UtcNow
                ? L["Restored copy available until {0}", until.ToLocalTime().ToString("g")].Value
                : L["In the Deep tier: request a restore to read it."].Value
            : null;
    }

    private async Task RequestRestoreAsync(int version)
    {
        _versionsBusy = true;
        StateHasChanged();
        try
        {
            var r = await Api.RequestRestoreAsync(new RequestRestoreRequest { ItemId = _versionsOf!.Id, Version = version });
            await MudTail.ToastAsync(r.EstimatedCost is { } cost && r.Currency is { } cur
                ? L["Restore requested. Estimated cost {0} {1}{2}.", cost.ToString("0.####"), cur, r.EstimateIsPlaceholder ? " " + L["(placeholder prices, not a quote)"].Value : ""].Value
                : L["Restore requested."].Value, "success");
            await LoadLifecycleAsync(_versionsOf!.Id);
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            await MudTail.ToastAsync(Describe(ex), "error");
        }
        finally
        {
            _versionsBusy = false;
            StateHasChanged();
        }
    }

    private string TierText(int version) => _tiers.TryGetValue(version, out var t)
        ? t.Moving is { } moving ? L["{0} → {1}", L[t.Tier.ToString()], L[moving.ToString()]].Value : L[t.Tier.ToString()].Value
        : "";

    /// <summary>Whether a hold keeps this version (a whole-file hold keeps them all).</summary>
    private bool IsHeld(int version) => _holds.Any(h => h.FileVersion is null || h.FileVersion == version);

    private Task RestoreVersionAsync(int number) => VersionsDoAsync(() => Api.RestoreVersionAsync(_versionsOf!.Id, number), refresh: true);

    private async Task DeleteVersionAsync(VersionDto version)
    {
        if (!await ConfirmAsync(L["Are you sure you want to permanently delete version {0}?", version.Number].Value, L["Delete"].Value)) return;
        await VersionsDoAsync(() => Api.DeleteVersionAsync(_versionsOf!.Id, version.Number), refresh: true);
    }

    private async Task OpenVersionAsync(int number)
    {
        try
        {
            var url = await StorageUi.LinkAsync(HttpClients, _versionsOf!.Id, inline: true, version: number);
            await Js.InvokeVoidAsync("open", url, "_blank", "noopener");
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            await MudTail.ToastAsync(Describe(ex), "error");
        }
    }

    private async Task VersionsDoAsync(Func<Task<ItemDetail>> call, bool refresh = false)
    {
        _versionsBusy = true;
        StateHasChanged();
        try
        {
            var detail = await call();
            _versions = detail.Versions.OrderByDescending(v => v.Number).ToList();
            await LoadLifecycleAsync(detail.Item.Id);
            if (refresh) await CallAsync("refresh");
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            await MudTail.ToastAsync(Describe(ex), "error");
        }
        finally
        {
            _versionsBusy = false;
            StateHasChanged();
        }
    }

    private void CloseVersions() => _versionsOf = null;

    /// <summary>"12.3 KB", as the explorer shows sizes (1024-based).</summary>
    internal static string SizeText(long bytes, IStringLocalizer L)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return Bidi.Isolate(unit == 0 ? $"{bytes} {L["bytes"]}" : $"{value:0.#} {units[unit]}");
    }

    // ───────── uploads ─────────

    /// <summary>
    /// Uploads the files the user dropped or picked, chunk by chunk (each chunk read from the browser), into the open
    /// folder; a picked folder keeps its structure. A name that is taken gets a number ("a (2).txt"), as Windows does
    /// when it keeps both.
    /// </summary>
    private async Task<object> UploadAsync(Guid folderId, JsonElement files)
    {
        var token = files.GetProperty("token").GetString()!;
        var list = files.GetProperty("files").EnumerateArray().Select(f => new
        {
            Index = f.GetProperty("index").GetInt32(),
            Name = f.GetProperty("name").GetString() ?? "file",
            Size = f.GetProperty("size").GetInt64(),
            Type = f.TryGetProperty("type", out var type) ? type.GetString() : null,
            Path = f.TryGetProperty("path", out var path) ? path.GetString() : null,
        }).ToList();

        var total = Math.Max(1, list.Sum(f => f.Size));
        long sent = 0;
        var done = new List<string>();
        var uploaded = new List<StorageFile>();
        var folders = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var n = 0; n < list.Count; n++)
            {
                var file = list[n];
                Guid? uploadId = null;
                try
                {
                    var parent = await FolderOfAsync(folderId, file.Path, folders, done);
                    var upload = await Api.StartUploadAsync(new StartUploadCommand
                    {
                        FolderId = parent, Name = file.Name, Size = file.Size,
                        ContentType = string.IsNullOrEmpty(file.Type) ? null : file.Type, Conflict = NameConflict.KeepBoth,
                    });
                    uploadId = upload.Id;
                    for (long offset = 0; offset < file.Size; offset += upload.ChunkSize)
                    {
                        var length = (int)Math.Min(upload.ChunkSize, file.Size - offset);
                        var bytes = await _explorer!.InvokeAsync<byte[]>("readFile", token, file.Index, offset, length);
                        using var chunk = new MemoryStream(bytes, writable: false);
                        await Api.WriteChunkAsync(upload.Id, offset, new FileParameter(chunk, file.Name, "application/octet-stream"));
                        sent += bytes.Length;
                        await ProgressAsync(L["Uploading {0} ({1} of {2})", file.Name, n + 1, list.Count], sent * 100 / total);
                    }
                    var item = await Api.CompleteUploadAsync(upload.Id);
                    uploadId = null;
                    if (parent == folderId)
                    {
                        done.Add(item.Id.ToString());
                        // Just written by the user (the API checks again when a handler opens it); the scan may still run.
                        uploaded.Add(new StorageFile(item.Id, item.Name, item.ContentType, false, StorageAccess.Read | StorageAccess.Write,
                            item.Scan == ScanStatus.Clean, item.Size, item.CurrentVersion, folderId));
                    }
                    await ProgressAsync(L["Uploading {0} ({1} of {2})", file.Name, n + 1, list.Count], sent * 100 / total);
                }
                catch (Exception ex) when (ex is not AccessTokenNotAvailableException)
                {
                    await MudTail.ToastAsync($"{file.Name}: {Describe(ex)}", "error");
                    if (uploadId is { } abandoned)
                        try { await Api.CancelUploadAsync(abandoned); } catch (Exception) { /* it expires by itself */ }
                    sent += file.Size;
                }
            }
        }
        finally
        {
            await CallAsync("releaseFiles", token);
            await ProgressAsync(null, 0);
        }

        if (folders.Count > 0) await CallAsync("refreshTree", folderId.ToString());
        OfferAfterUpload(folderId, uploaded);
        return new { refresh = true, select = done.ToArray() };
    }

    /// <summary>The folder a file of a picked folder goes to ("photos/2026/a.jpg" → photos/2026), made when missing.</summary>
    private async Task<Guid> FolderOfAsync(Guid root, string? path, Dictionary<string, Guid> made, List<string> selectInRoot)
    {
        var parts = (path ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parent = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var key = string.Join('/', parts.Take(i + 1));
            if (!made.TryGetValue(key, out var id))
            {
                var existing = (await Api.ListFolderAsync(parent)).Items
                    .FirstOrDefault(x => x.Kind == ItemKind.Folder && string.Equals(x.Name, parts[i], StringComparison.OrdinalIgnoreCase));
                id = existing?.Id ?? (await Api.CreateFolderAsync(new CreateFolderCommand { ParentId = parent, Name = parts[i] })).Id;
                made[key] = id;
                if (parent == root) selectInRoot.Add(id.ToString());
            }
            parent = id;
        }
        return parent;
    }

    private Task ProgressAsync(string? label, long value) =>
        CallAsync("setProgress", label is null ? null : new { label, value = (int)Math.Clamp(value, 0, 100) });

    // ───────── items ─────────

    private object ToFolder(ItemDto folder) => new
    {
        id = folder.Id.ToString(),
        name = NameOf(folder),
        kind = "folder",
        deny = FolderDeny(folder.Rights).Concat(AllPlaceMenuIds).ToArray(),
    };

    private object ToItem(ItemDto item, int folderRights, List<DetailRow>? extra, bool inPublicFolder)
    {
        var file = Remember(item);
        var notChoosable = NotChoosable(item, inPublicFolder);
        return new
        {
            id = item.Id.ToString(),
            name = NameOf(item),
            kind = item.Kind == ItemKind.Folder ? "folder" : "file",
            modified = item.ModifiedAt,
            created = item.CreatedAt,
            size = item.Kind == ItemKind.File ? item.Size : (long?)null,
            contentType = item.ContentType,
            hasChildren = item.HasSubfolders,
            version = item.Version,
            thumbnail = item.Withdrawn is null ? item.ThumbnailUrl?.OriginalString : null,
            // The withdrawn badge: MudTail shows "type" in the Type column and on tiles, "icon" instead of the file's, "tooltip" on hover.
            icon = item.Withdrawn is null ? null : "eyeOff",
            type = item.Withdrawn is { } w ? WithdrawnText(w) : null,
            tooltip = item.Withdrawn is { } t ? item.Name + "\n" + WithdrawnText(t) : notChoosable is null ? null : item.Name + "\n" + notChoosable,
            // In the picker a file that cannot be chosen is faded; every command on it stays.
            hidden = notChoosable is not null,
            properties = Properties(item, extra),
            deny = ItemDeny(item, folderRights)
                .Concat(file.IsFolder ? OpenWithIds : _openWith.Deny(file).Concat(AllPlaceMenuIds))
                .Concat(file.IsFolder || _openWith.Default(file, OpenWithVerbs.Edit) is null ? ["edit"] : [])
                .Distinct().ToArray(),
        };
    }

    /// <summary>The details pane's rows: the virus check when it is not clean, then other modules' rows.</summary>
    private object[]? Properties(ItemDto item, List<DetailRow>? extra)
    {
        var rows = new List<object>();
        if (item.Scan != ScanStatus.Clean) rows.Add(new { label = L["Virus check"].Value, value = ScanText(item.Scan) });
        if (item.Withdrawn is { } w)
            rows.Add(new { label = L["Withdrawn"].Value, value = $"{WithdrawnText(w)} · {w.At.ToLocalTime():g}" });
        if (extra is not null) rows.AddRange(extra.Select(r => new { label = r.Label, value = r.Value }));
        return rows.Count == 0 ? null : [.. rows];
    }

    /// <summary>"Withdrawn (legal)", "Version 3 withdrawn (rights)".</summary>
    private string WithdrawnText(WithdrawnState w)
    {
        var reason = w.Reason switch { "legal" => L["Legal"].Value, "rights" => L["Rights"].Value, _ => L["Editorial"].Value };
        return w.Version is { } v ? L["Version {0} withdrawn ({1})", v, reason].Value : L["Withdrawn ({0})", reason].Value;
    }

    private string ScanText(ScanStatus scan) => scan == ScanStatus.Infected
        ? L["Infected: quarantined"].Value
        : L["Waiting for the virus check"].Value;

    private string NameOf(ItemDto item) => DisplayName(item.Id, item.Role, item.Name);

    private string CrumbName(Crumb crumb) => DisplayName(crumb.Id, crumb.Role, crumb.Name);

    /// <summary>The top folders in the user's language; the user's own home folder (named after the user id) is "My files".</summary>
    private string DisplayName(Guid id, FolderRole role, string name) => role switch
    {
        FolderRole.Root => L["Files"].Value,
        FolderRole.Homes => L["Users"].Value,
        FolderRole.Home when id == _roots?.Home.Id => L["My files"].Value,
        _ => name,
    };

    /// <summary>What the rights refuse on an item. Renaming, moving and deleting need Delete on it or DeleteChildren
    /// on its folder; reading a file needs ListFolder (ReadData); top folders and home folders stay where they are.</summary>
    private static string[] ItemDeny(ItemDto item, int folderRights)
    {
        var deny = new List<string>();
        if (!Has(item.Rights, Rights.Share)) deny.Add("share");
        if (!Has(item.Rights, Rights.ReadPermissions)) deny.Add("security");
        // "edit" (the explorer's own, for images) follows the best Edit handler: see ToItem.
        deny.AddRange(BinOnly);
        if (item.Kind == ItemKind.Folder) deny.Add("versions");
        var removable = item.Role == FolderRole.Normal && (Has(item.Rights, Rights.Delete) || Has(folderRights, Rights.DeleteChildren));
        if (!removable) deny.AddRange(["rename", "delete", "cut", "moveTo"]);
        if (!Has(item.Rights, Rights.ListFolder)) deny.AddRange(["open", "download", "copy", "copyTo"]);
        if (item.Kind == ItemKind.Folder) deny.Add("download");
        // Not scanned yet, or infected: nothing hands its bytes out (the server refuses too).
        if (item.Kind == ItemKind.File && item.Scan != ScanStatus.Clean) deny.AddRange(["open", "download", "share"]); // Previous versions stays: restoring a clean one recovers the file
        // Withdrawn: nothing hands its bytes out or copies them (the server refuses too); Withdraw… / Reinstate… stay.
        if (item.Withdrawn is not null) deny.AddRange(["open", "openTab", "download", "share", "edit", "copy", "copyTo"]);
        return [.. deny.Distinct()];
    }

    /// <summary>What the rights refuse in the open folder.</summary>
    private static string[] FolderDeny(int rights)
    {
        var deny = new List<string>(BinOnly);
        if (!Has(rights, Rights.ReadPermissions)) deny.Add("security");
        if (!Has(rights, Rights.CreateFolders)) deny.Add("newFolder");
        if (!Has(rights, Rights.CreateFiles))
        {
            deny.Add("upload");
            deny.AddRange(BlankDocuments.MenuIds);
        }
        if (!Has(rights, Rights.CreateFiles) && !Has(rights, Rights.CreateFolders)) deny.AddRange(["paste", "moveTo", "copyTo"]);
        return [.. deny];
    }

    private static bool Has(int rights, Rights right) => (rights & (int)right) == (int)right;

    /// <summary>StorageRights of the server (the API sends them as a number).</summary>
    [Flags]
    private enum Rights
    {
        ListFolder = 0x1,
        CreateFiles = 0x2,
        CreateFolders = 0x4,
        DeleteChildren = 0x40,
        Delete = 0x10000,
        ReadPermissions = 0x20000,
        Share = 0x1000000,
    }

    /// <summary>An item as the explorer sends it back (the fields this page gave it).</summary>
    private sealed record Picked(Guid Id, string Name, bool IsFolder, int? Version, string? ContentType)
    {
        public static Picked? From(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object || !Guid.TryParse(Text(e, "id"), out var id)) return null;
            int? version = e.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
            return new Picked(id, Text(e, "name") ?? "", Text(e, "kind") == "folder", version, Text(e, "contentType"));
        }
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Guid? Id(JsonElement e, string name) => Guid.TryParse(Text(e, name), out var id) ? id : null;

    // ───────── pinned folders (Quick access), kept in this browser ─────────

    private async Task<JsonElement?> PinnedAsync()
    {
        try
        {
            var json = await Js.InvokeAsync<string?>("localStorage.getItem", PinnedKey);
            return string.IsNullOrEmpty(json) ? null : JsonDocument.Parse(json).RootElement.Clone();
        }
        catch (Exception) { return null; }
    }

    private async Task SavePinnedAsync(string json)
    {
        try { await Js.InvokeVoidAsync("localStorage.setItem", PinnedKey, json); }
        catch (Exception) { /* private window: Quick access lasts for this visit */ }
    }

    // ───────── plumbing ─────────

    private async Task CallAsync(string method, params object?[] args)
    {
        if (_disposed) return;
        try
        {
            var explorer = await _created.Task;
            if (!_disposed) await explorer.InvokeVoidAsync(method, args);
        }
        catch (TaskCanceledException) { } // the explorer was never made
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) { }
    }

    private string Describe(Exception ex) => StorageUi.Describe(ex, L);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (Picking is not null)
        {
            try { await Js.InvokeVoidAsync("storagePicker.closed"); }
            catch (JSDisconnectedException) { }
        }
        if (_explorer is not null)
        {
            try
            {
                await _explorer.InvokeVoidAsync("dispose");
                await _explorer.DisposeAsync();
            }
            catch (JSDisconnectedException) { }
        }
        _self?.Dispose();
    }
}
