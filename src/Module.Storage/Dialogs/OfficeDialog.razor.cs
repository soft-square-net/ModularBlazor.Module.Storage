using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.ModularBlazor.Abstractions.MudTail;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>
/// The office editor window (Collabora Online over WOPI). It asks the API for an editing session, then posts the access
/// token as a form into its frame, as WOPI prescribes. It also answers the editor's messages (js/module.js): Save As asks
/// for a name here, then the editor writes the new file and continues with it; a rename or a Save As retitles it.
/// Several documents can be open at once, each in its own window. An editor that does not load in time gets a message with
/// Retry and Download (<see cref="OfficeLoadWatch"/>).
/// </summary>
public partial class OfficeDialog : ComponentBase, IAsyncDisposable
{
    /// <param name="Switched">The editor continues with another file (after a Save As).</param>
    private sealed record OfficeFile(Guid Id, string Name, OfficeSessionDto Session, bool Switched = false)
    {
        public bool Editing => Session.Mode == "edit";
    }

    [CascadingParameter] public IDialogReference Dialog { get; set; } = default!;
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private MudTailRuntime MudTail { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());

    /// <summary>Each window posts into its own frame.</summary>
    private readonly string _frameName = "st-office-" + Guid.NewGuid().ToString("N");
    private OfficeFile? _office;
    private string? _error;
    private Guid? _fileId;
    private OfficeLoadWatch? _load;
    private bool _posted;
    private bool _changed;
    private bool _disposed;
    private ElementReference _form;
    private ElementReference _frame;
    private IJSObjectReference? _link;
    private DotNetObjectReference<OfficeDialog>? _self;
    private string? _saveAs;

    private StorageClient Api => StorageUi.Api(HttpClients);
    private OfficeLoadWatch Load => _load ??= new(TimeProvider.System, () => _ = InvokeAsync(StateHasChanged));

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender) await OpenAsync();
        else if (_office is not null && !_posted)
        {
            _posted = true;
            await PostFormAsync();
        }
    }

    private async Task OpenAsync()
    {
        try
        {
            var parameters = Dialog.GetParameters<OpenWithParameters>();
            if (parameters?.File is not { } file || !Guid.TryParse(file.Id, out var id))
            {
                _error = L["No file was given to edit."];
                return;
            }
            _fileId = id;
            var origin = new Uri(Navigation.BaseUri).GetLeftPart(UriPartial.Authority);
            var session = await Api.OpenOfficeSessionAsync(id, new OpenOfficeSessionRequest
            {
                HostOrigin = origin, Language = CultureInfo.CurrentUICulture.Name,
            });
            _office = new OfficeFile(id, session.FileName, session);
            _changed = _office.Editing;
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            _error = StorageUi.Describe(ex, L);
        }
        finally
        {
            StateHasChanged();
        }
    }

    /// <summary>Posts the session's token into the frame, once the form is in the page.</summary>
    private async Task PostFormAsync()
    {
        try
        {
            // form.submit(), with no script of our own for one call. Blazor caches what it resolves with its "this", so a
            // path to the form would keep the first form; Object(form) is the form itself, a reference new for every session.
            await using var form = await Js.InvokeAsync<IJSObjectReference>("Object", _form);
            await ListenAsync();
            // Without the listener nothing would report the editor's loading.
            if (_link is not null) Load.Start();
            await form.InvokeVoidAsync("submit");
        }
        catch (JSException ex)
        {
            Load.Stop();
            _error = StorageUi.Describe(ex, L);
            StateHasChanged();
        }
    }

    /// <summary>A new session in a new frame: after the editor did not load, or the session could not be opened.</summary>
    private async Task RetryAsync()
    {
        Load.Stop();
        await StopListeningAsync();
        _office = null;
        _error = null;
        _saveAs = null;
        _posted = false;
        StateHasChanged();
        await OpenAsync();
    }

    private async Task DownloadAsync()
    {
        if (_fileId is not { } id) return;
        try { await Js.InvokeVoidAsync("open", await StorageUi.LinkAsync(HttpClients, id, inline: false), "_blank", "noopener"); }
        catch (Exception ex) when (ex is not AccessTokenNotAvailableException) { await MudTail.ToastAsync(StorageUi.Describe(ex, L), "error"); }
    }

    /// <summary>Listens to the editor's messages (from its frame and its origin only).</summary>
    private async Task ListenAsync()
    {
        await StopListeningAsync();
        if (_office is not { } office) return;
        _self ??= DotNetObjectReference.Create(this);
        var origin = office.Session.EditorUrl.GetLeftPart(UriPartial.Authority);
        try { _link = await Js.InvokeAsync<IJSObjectReference>("storageOffice.connect", _frame, origin, _self); }
        catch (JSException) { /* the module's script is missing: the editor works, Save As from its menu does not */ }
    }

    private async Task StopListeningAsync()
    {
        if (_link is not { } link) return;
        _link = null;
        try
        {
            await link.InvokeVoidAsync("dispose");
            await link.DisposeAsync();
        }
        catch (JSDisconnectedException) { }
    }

    /// <summary>How far the editor is (App_LoadingStatus).</summary>
    [JSInvokable]
    public Task OnOfficeLoading(string? status)
    {
        Load.Report(status);
        return Task.CompletedTask;
    }

    /// <summary>The editor's Save As (or a download as another format): ask for the new file's name.</summary>
    [JSInvokable]
    public Task OnOfficeSaveAs(string? format)
    {
        if (_office is not { Editing: true } office) return Task.CompletedTask;
        var extension = string.IsNullOrWhiteSpace(format) ? Extension(office.Name) : format.Trim().TrimStart('.').ToLowerInvariant();
        var dot = office.Name.LastIndexOf('.');
        var stem = dot > 0 ? office.Name[..dot] : office.Name;
        _saveAs = extension is null ? stem : $"{stem}.{extension}";
        StateHasChanged();
        return Task.CompletedTask;
    }

    private async Task SaveAsAsync()
    {
        var name = _saveAs?.Trim();
        _saveAs = null;
        if (string.IsNullOrEmpty(name) || _office is not { } office || _link is not { } link) return;
        // No extension: the document's own (the editor picks the format by the extension).
        if (Extension(name) is null && Extension(office.Name) is { } extension) name += "." + extension;
        try { await link.InvokeVoidAsync("saveAs", name); }
        catch (JSException ex) { await MudTail.ToastAsync(StorageUi.Describe(ex, L), "error"); }
    }

    /// <summary>The editor saved the document under a new name (Save As: it continues with the new file).</summary>
    [JSInvokable]
    public Task OnOfficeSavedAs(string fileName)
    {
        if (_office is not { } office) return Task.CompletedTask;
        _office = office with { Name = fileName, Switched = true };
        _changed = true;
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>The open file was renamed in the editor.</summary>
    [JSInvokable]
    public Task OnOfficeRenamed(string name)
    {
        if (_office is not { } office) return Task.CompletedTask;
        var extension = Extension(office.Name);
        _office = office with { Name = extension is null || Extension(name) is not null ? name : $"{name}.{extension}" };
        _changed = true;
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>The editor exported a copy (Export as PDF) next to the file.</summary>
    [JSInvokable]
    public Task OnOfficeExported()
    {
        _changed = true;
        return Task.CompletedTask;
    }

    [JSInvokable]
    public async Task OnOfficeSaveFailed(string? reason) =>
        await MudTail.ToastAsync(string.IsNullOrWhiteSpace(reason) ? L["The document could not be saved under that name."].Value : reason, "error");

    [JSInvokable]
    public Task OnOfficeClose() => CloseAsync();

    /// <summary>
    /// Closes the window. The editor saves the document when its last viewer leaves; after an editing session the File
    /// Browser refreshes (<c>{ changed: true }</c>).
    /// </summary>
    private async Task CloseAsync()
    {
        _load?.Stop();
        await StopListeningAsync();
        if (_changed) Dialog.Close(new OpenWithResult(true));
        else Dialog.Cancel();
    }

    private static string? Extension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 || dot == name.Length - 1 ? null : name[(dot + 1)..].ToLowerInvariant();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _load?.Dispose();
        await StopListeningAsync();
        _self?.Dispose();
    }
}
