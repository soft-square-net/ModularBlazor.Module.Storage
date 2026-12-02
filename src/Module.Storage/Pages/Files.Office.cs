using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.JSInterop;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// The office editor (Collabora Online over WOPI). Opening a document the editor supports (from the explorer's Open,
/// or a double-click) asks the API for an editing session, then posts its access token as a form into a frame, as WOPI
/// prescribes (the token stays out of the address bar, the history and the logs). The editor reads the file from
/// Storage itself, server to server; the browser never holds the bytes. A document opens for editing when the user may
/// write it (the editor saves it back through Storage: autosaves go into one version, a save the user asks for closes
/// it), otherwise to read, print and download. Closing the editor saves what is left, and refreshes the folder.
/// </summary>
public partial class Files
{
    private sealed record OfficeFile(Guid Id, string Name, OfficeSessionDto Session)
    {
        public bool Editing => Session.Mode == "edit";
    }

    [Inject] private NavigationManager Navigation { get; set; } = default!;

    /// <summary>The extensions the editor opens (null: not asked yet; empty: the editor is off or unreachable).</summary>
    private IReadOnlyDictionary<string, bool>? _officeExtensions;
    private OfficeFile? _office;
    private bool _officePending; // the modal is rendering; the form is posted after it
    private ElementReference _officeForm;

    private async Task<IReadOnlyDictionary<string, bool>> OfficeExtensionsAsync()
    {
        if (_officeExtensions is { } known) return known;
        try
        {
            var capabilities = await Api.GetOfficeCapabilitiesAsync();
            _officeExtensions = capabilities.Enabled
                ? capabilities.Extensions.ToDictionary(e => e.Extension, e => e.CanEdit, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, bool>();
        }
        catch (Exception ex) when (ex is not AccessTokenNotAvailableException)
        {
            _officeExtensions = new Dictionary<string, bool>(); // an older API without the editor: open files as before
        }
        return _officeExtensions;
    }

    /// <summary>Whether the editor opens this file (by its extension).</summary>
    private async Task<bool> OpensInOfficeAsync(Picked file) =>
        !file.IsFolder && Extension(file.Name) is { } extension && (await OfficeExtensionsAsync()).ContainsKey(extension);

    private static string? Extension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 || dot == name.Length - 1 ? null : name[(dot + 1)..].ToLowerInvariant();
    }

    private async Task OpenOfficeAsync(Picked file)
    {
        if (_office is not null) await CloseOfficeAsync();
        try
        {
            var origin = new Uri(Navigation.BaseUri).GetLeftPart(UriPartial.Authority);
            var session = await Api.OpenOfficeSessionAsync(file.Id, new OpenOfficeSessionRequest
            {
                HostOrigin = origin, Language = CultureInfo.CurrentUICulture.Name,
            });
            _office = new OfficeFile(file.Id, session.FileName, session);
            _officePending = true;
            StateHasChanged();
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            await MudTail.ToastAsync(Describe(ex), "error");
        }
    }

    /// <summary>Posts the session's token into the frame, once the modal is in the page (from OnAfterRenderAsync).</summary>
    private async Task PostOfficeFormAsync()
    {
        try
        {
            // form.submit(), with no script of our own for one call. Blazor resolves an identifier through objects only
            // ("HTMLFormElement.prototype..." fails: a constructor is a function) and caches what it resolves with its
            // "this", so a path to the form would keep the first form. Object(form) is the form itself: a reference to
            // it, new for every session, takes the call.
            await using var form = await Js.InvokeAsync<IJSObjectReference>("Object", _officeForm);
            await form.InvokeVoidAsync("submit");
        }
        catch (JSException ex)
        {
            await MudTail.ToastAsync(Describe(ex), "error");
            await CloseOfficeAsync();
        }
    }

    private async Task DownloadOfficeFileAsync()
    {
        if (_office is not { } file) return;
        try { await Js.InvokeVoidAsync("open", await LinkAsync(file.Id, inline: false), "_blank", "noopener"); }
        catch (Exception ex) when (ex is not AccessTokenNotAvailableException) { await MudTail.ToastAsync(Describe(ex), "error"); }
    }

    private async Task CloseOfficeAsync()
    {
        var edited = _office?.Editing == true;
        _office = null;
        _officePending = false;
        StateHasChanged();
        // The editor saves the document when its last viewer leaves; the folder then shows the new version.
        if (edited) await CallAsync("refresh");
    }
}
