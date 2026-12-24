using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.ModularBlazor.Abstractions.Lookups;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Dialogs;

public partial class SaveFileDialog : ComponentBase
{
    [CascadingParameter] public IDialogReference Dialog { get; set; } = default!;
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;
    [Inject] private ILookupService Lookups { get; set; } = default!;

    /// <summary>The caller's parameters (web JSON).</summary>
    private sealed record Parameters(string? Name, string? Text, string? Base64, string? ContentType, string? FolderId, bool? PreferPublic);

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(typeof(StorageBrowser));

    private StorageBrowser? _browser;
    private Guid? _start;
    private bool _ready; // the browser reads its start folder once, when it is made
    private FolderView? _folder;
    private byte[]? _bytes;
    private string? _contentType;
    private string _name = "";
    private ItemDto? _replacing;
    private bool _busy;
    private string? _error;

    protected override async Task OnInitializedAsync()
    {
        var parameters = Dialog.GetParameters<Parameters>();
        _start = Guid.TryParse(parameters?.FolderId, out var start) ? start : null;
        _bytes = SaveFile.Content(parameters?.Text, parameters?.Base64);
        _contentType = string.IsNullOrWhiteSpace(parameters?.ContentType) ? null : parameters.ContentType.Trim();
        _name = SaveFile.Clean(parameters?.Name);
        if (_bytes is null) _error = L["There is nothing to save."];
        if (_start is null && parameters?.PreferPublic == true) _start = await PublicFolders.StartAsync(Lookups);
        _ready = true;
    }

    private string Name => SaveFile.Clean(_name);

    private bool CanSave => !_busy && _bytes is not null && _replacing is null && SaveFile.CanAdd(_folder) && SaveFile.Check(Name) is null;

    private void FolderChanged(FolderView? folder)
    {
        _folder = folder;
        _replacing = null;
    }

    /// <summary>A file of the folder clicked: its name, to save over it (Windows' Save As does the same).</summary>
    private void FileClicked(ItemDto file)
    {
        if (_busy) return;
        _name = file.Name;
        _replacing = null;
    }

    private void NameChanged(ChangeEventArgs e)
    {
        _name = e.Value as string ?? "";
        _replacing = null;
    }

    private Task KeyAsync(KeyboardEventArgs e) => e.Key == "Enter" && CanSave ? SaveAsync() : Task.CompletedTask;

    /// <summary>Why Save is off, or where the file goes.</summary>
    private string Hint()
    {
        if (_folder is null) return L["Open the folder to save into."];
        if (!SaveFile.CanAdd(_folder)) return L["You cannot add files to this folder."];
        return SaveFile.Check(Name) switch
        {
            SaveFile.NameProblem.Empty => L["Type a name."],
            SaveFile.NameProblem.TooLong => L["A name can have at most 255 characters."],
            SaveFile.NameProblem.Characters => L["A name cannot contain any of these characters: \\ / : * ? \" < > |"],
            SaveFile.NameProblem.ReservedName => L["\"{0}\" is a reserved name.", Name],
            _ => L["Saved into \"{0}\".", _browser?.NameOf(_folder.Folder) ?? _folder.Folder.Name],
        };
    }

    private Task SaveAsync()
    {
        if (!CanSave) return Task.CompletedTask;
        switch (SaveFile.Existing(_folder, Name))
        {
            case { Kind: ItemKind.Folder }:
                _error = L["A folder in it has this name. Choose another name."];
                return Task.CompletedTask;
            case { } file:
                _replacing = file;
                return Task.CompletedTask;
            default:
                return UploadAsync(replace: false);
        }
    }

    private Task ReplaceAsync() => UploadAsync(replace: true);

    private async Task UploadAsync(bool replace)
    {
        if (_folder is not { } folder || _bytes is null) return;
        _busy = true;
        _error = null;
        StateHasChanged();
        try
        {
            var file = await SaveFile.UploadAsync(StorageUi.Api(HttpClients), folder.Folder.Id, Name, _contentType, _bytes, replace);
            Dialog.Close(SaveFile.Result(file, folder.Folder.Id, replace));
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (StorageApiException conflict) when (conflict.StatusCode == 409 && !replace)
        {
            // Someone added the name since the folder was listed: list it again and ask.
            if (_browser is not null) await _browser.OpenAsync(folder.Folder.Id);
            _replacing = SaveFile.Existing(_folder, Name) is { Kind: ItemKind.File } taken ? taken : null;
            if (_replacing is null) _error = L["The name is taken. Choose another name."];
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            _replacing = null;
            _error = ex is StorageApiException { StatusCode: 403 } && replace
                ? L["You cannot replace this file. Save it under another name."]
                : StorageUi.Describe(ex, L);
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }
}
