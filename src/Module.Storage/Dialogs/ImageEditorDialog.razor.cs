using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.ModularBlazor.Abstractions.MudTail;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>
/// The image editor window (MudTail's imageEditor, from UI.MudTail) and the image's focal point. Saving is an ordinary
/// upload, so the server checks the rights, the quota and the virus scan as for any upload. It reads the file again
/// through the API whoever opened it (the File Browser, another module).
/// </summary>
public partial class ImageEditorDialog : ComponentBase, IAsyncDisposable
{
    /// <summary>The types the editor saves back as they are (the browser encodes them).</summary>
    internal static readonly IReadOnlyDictionary<string, string> EditableTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["image/jpeg"] = "jpeg", ["image/png"] = "png", ["image/webp"] = "webp",
    };

    private const double FocalBoxWidth = 640, FocalBoxHeight = 440, PreviewWidth = 132;

    [CascadingParameter] public IDialogReference Dialog { get; set; } = default!;
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private MudTailRuntime MudTail { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());

    private sealed record EditedFile(Guid Id, string Name, string ContentType, string Format, Guid FolderId, bool CanWrite);

    private EditedFile? _file;
    private string _verb = OpenWithVerbs.Edit;
    private string? _error;
    private bool _loading = true;
    private ElementReference _host;
    private IJSObjectReference? _editor;
    private DotNetObjectReference<ImageEditorDialog>? _self;
    private bool _editorPending;
    private bool _editorChanged;
    private bool _busy;
    private bool _confirmDiscard;
    private bool _disposed;
    /// <summary>The last version a save made (null: nothing saved yet).</summary>
    private string? _saved;

    private StorageClient Api => StorageUi.Api(HttpClients);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender) await LoadAsync();
        if (_editorPending)
        {
            _editorPending = false;
            await CreateEditorAsync();
        }
    }

    /// <summary>Reads the file (the API checks that the user may), then opens the editor or the focal point.</summary>
    private async Task LoadAsync()
    {
        try
        {
            var parameters = Dialog.GetParameters<OpenWithParameters>();
            if (parameters?.File is not { } file || !Guid.TryParse(file.Id, out var id))
            {
                _error = L["No file was given to edit."];
                return;
            }
            _verb = string.IsNullOrWhiteSpace(parameters.Verb) ? OpenWithVerbs.Edit : parameters.Verb.ToLowerInvariant();
            var detail = await Api.GetItemAsync(id);
            var item = detail.Item;
            if (item.Kind != ItemKind.File || item.ContentType is not { } type || !EditableTypes.TryGetValue(type, out var format))
            {
                _error = L["Only JPEG, PNG and WebP images can be edited."];
                return;
            }
            if (item.Scan != ScanStatus.Clean)
            {
                _error = L["Waiting for the virus check"];
                return;
            }
            if (item.ParentId is not { } folder)
            {
                _error = L["not found, or not visible to you."];
                return;
            }
            var canWrite = (item.Rights & StorageAccess.Write) == StorageAccess.Write;
            _file = new EditedFile(id, item.Name, type, format, folder, canWrite);
            if (_verb == OpenWithVerbs.Describe) await OpenFocalPointAsync();
            else _editorPending = true;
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
            _loading = false;
            StateHasChanged();
        }
    }

    private async Task CreateEditorAsync()
    {
        if (_file is not { } file || _editor is not null || _disposed) return;
        try
        {
            var runtime = await MudTail.GetAsync();
            if (runtime is null)
            {
                _error = L["The explorer needs the MudTail runtime (UI.MudTail), which is not active."];
                return;
            }
            _self ??= DotNetObjectReference.Create(this);
            var src = await StorageUi.LinkAsync(HttpClients, file.Id, inline: true);
            _editor = await runtime.InvokeAsync<IJSObjectReference>("create", "imageEditor", _host, new
            {
                src,
                sizes = Array.Empty<object>(), // one output: the edited image at its own size
                format = file.Format,
                quality = 0.92,
                fileName = Path.GetFileNameWithoutExtension(file.Name),
                height = "100%",
            }, _self);
        }
        catch (Exception ex) when (ex is not AccessTokenNotAvailableException)
        {
            _error = StorageUi.Describe(ex, L);
        }
        StateHasChanged(); // the bar's buttons wait for the editor
    }

    /// <summary>The editor's events: a first change, or an image that cannot be opened.</summary>
    [JSInvokable]
    public Task OnMudEvent(string name, JsonElement payload)
    {
        switch (name)
        {
            case "change" when !_editorChanged:
                _editorChanged = true;
                StateHasChanged();
                break;
            case "error":
                _ = MudTail.ToastAsync(payload.ValueKind == JsonValueKind.String ? payload.GetString() ?? "" : L["The image could not be opened."].Value, "error");
                break;
        }
        return Task.CompletedTask;
    }

    /// <summary>Saves the edited image: a new version of the file, or a copy next to it.</summary>
    private async Task SaveAsync(bool copy)
    {
        if (_file is not { } file || _editor is null || _busy) return;
        _busy = true;
        StateHasChanged();
        Guid? uploadId = null;
        try
        {
            var bytes = await _editor.InvokeAsync<byte[]?>("exportImage", file.Format, 0.92);
            if (bytes is null || bytes.Length == 0) throw new InvalidOperationException(L["The image could not be exported."]);
            var upload = await Api.StartUploadAsync(new StartUploadCommand
            {
                FolderId = file.FolderId, Name = file.Name, Size = bytes.Length, ContentType = file.ContentType,
                Conflict = copy ? NameConflict.KeepBoth : NameConflict.Replace,
            });
            uploadId = upload.Id;
            for (var offset = 0; offset < bytes.Length; offset += upload.ChunkSize)
            {
                var length = (int)Math.Min(upload.ChunkSize, bytes.Length - offset);
                using var chunk = new MemoryStream(bytes, offset, length, writable: false);
                await Api.WriteChunkAsync(upload.Id, offset, new FileParameter(chunk, file.Name, "application/octet-stream"));
            }
            var item = await Api.CompleteUploadAsync(upload.Id);
            uploadId = null;
            _editorChanged = false;
            _saved = copy ? _saved ?? "" : item.CurrentVersion.ToString(CultureInfo.InvariantCulture);
            await MudTail.ToastAsync(copy
                ? L["Saved as \"{0}\".", item.Name].Value
                : L["Saved as version {0} of \"{1}\".", item.CurrentVersion, item.Name].Value, "success");
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            await MudTail.ToastAsync(StorageUi.Describe(ex, L), "error");
            if (uploadId is { } abandoned)
                try { await Api.CancelUploadAsync(abandoned); } catch (Exception) { /* it expires by itself */ }
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }

    /// <summary>Close: asks first when there are unsaved edits.</summary>
    private Task CloseAsync()
    {
        if (_editorChanged)
        {
            _confirmDiscard = true;
            return Task.CompletedTask;
        }
        Finish();
        return Task.CompletedTask;
    }

    private Task DiscardAsync()
    {
        _confirmDiscard = false;
        _editorChanged = false;
        Finish();
        return Task.CompletedTask;
    }

    /// <summary>Closes the window: with <c>{ changed, version }</c> when something was saved (the File Browser refreshes).</summary>
    private void Finish()
    {
        if (_saved is null && !_focalSaved) Dialog.Cancel();
        else Dialog.Close(new OpenWithResult(true, string.IsNullOrEmpty(_saved) ? null : _saved));
    }

    // ───────── focal point ─────────

    private ImageInfo? _focal;
    private string? _focalSrc;
    private double _focalX, _focalY;
    private bool _focalOpen, _focalBusy, _focalSaved;

    private bool FocalChanged => _focal is { } info && (Math.Abs(info.FocalX - _focalX) > 0.0005 || Math.Abs(info.FocalY - _focalY) > 0.0005);

    private async Task OpenFocalPointAsync()
    {
        if (_file is not { } file || _focalBusy) return;
        _focalBusy = true;
        try
        {
            _focal = await Api.GetImageInfoAsync(file.Id);
            _focalSrc = await StorageUi.LinkAsync(HttpClients, file.Id, inline: true);
            (_focalX, _focalY) = (_focal.FocalX, _focal.FocalY);
            _focalOpen = true;
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            await MudTail.ToastAsync(StorageUi.Describe(ex, L), "error");
        }
        finally
        {
            _focalBusy = false;
            StateHasChanged();
        }
    }

    /// <summary>Back to the editor (made now when the window opened on the focal point).</summary>
    private Task BackToEditingAsync()
    {
        _focalOpen = false;
        _focal = null;
        _focalSrc = null;
        if (_editor is null) _editorPending = true;
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>The image's size on screen: fitted into the box, never larger than the image.</summary>
    private (double Width, double Height) FocalBox()
    {
        if (_focal is not { Width: > 0, Height: > 0 } info) return (FocalBoxWidth, FocalBoxHeight);
        var scale = Math.Min(1, Math.Min(FocalBoxWidth / info.Width, FocalBoxHeight / info.Height));
        return (Math.Round(info.Width * scale), Math.Round(info.Height * scale));
    }

    private void PickFocalPoint(MouseEventArgs e)
    {
        var (width, height) = FocalBox();
        _focalX = Math.Round(Math.Clamp(e.OffsetX / width, 0, 1), 3);
        _focalY = Math.Round(Math.Clamp(e.OffsetY / height, 0, 1), 3);
    }

    /// <summary>Arrow keys move the point by 1 % (Shift: 10 %), for those not using a pointer.</summary>
    private void NudgeFocalPoint(KeyboardEventArgs e)
    {
        var step = e.ShiftKey ? 0.1 : 0.01;
        switch (e.Key)
        {
            case "ArrowLeft": _focalX = Math.Round(Math.Max(0, _focalX - step), 3); break;
            case "ArrowRight": _focalX = Math.Round(Math.Min(1, _focalX + step), 3); break;
            case "ArrowUp": _focalY = Math.Round(Math.Max(0, _focalY - step), 3); break;
            case "ArrowDown": _focalY = Math.Round(Math.Min(1, _focalY + step), 3); break;
        }
    }

    private async Task SaveFocalPointAsync(bool reset)
    {
        if (_file is not { } file || _focalBusy) return;
        _focalBusy = true;
        StateHasChanged();
        try
        {
            _focal = await Api.SetFocalPointAsync(file.Id, reset ? new FocalPointRequest() : new FocalPointRequest { X = _focalX, Y = _focalY });
            (_focalX, _focalY) = (_focal.FocalX, _focal.FocalY);
            _focalSaved = true;
            await MudTail.ToastAsync(reset ? L["The focal point is back in the centre."].Value : L["Focal point saved."].Value, "success");
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            await MudTail.ToastAsync(StorageUi.Describe(ex, L), "error");
        }
        finally
        {
            _focalBusy = false;
            StateHasChanged();
        }
    }

    private static string Px(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "px";

    private static string Percent(double value) => (value * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// A crop's preview: the image as a background, scaled and moved so the box shows the part the server cuts (the same
    /// rule: as large as the ratio allows, centred on the point, kept inside the image).
    /// </summary>
    private string CropPreviewStyle(ImageCropDto crop)
    {
        if (_focal is not { Width: > 0, Height: > 0 } info || crop.Ratio <= 0) return "";
        double w = info.Width, h = info.Height;
        var cropW = Math.Min(w, Math.Round(h * crop.Ratio));
        var cropH = Math.Min(h, Math.Round(cropW / crop.Ratio));
        var x = Math.Clamp(Math.Round(_focalX * w - cropW / 2), 0, w - cropW);
        var y = Math.Clamp(Math.Round(_focalY * h - cropH / 2), 0, h - cropH);
        var scale = PreviewWidth / cropW;
        return $"inline-size:{Px(PreviewWidth)};block-size:{Px(cropH * scale)};background-image:url(\"{_focalSrc}\");" +
               $"background-size:{Px(w * scale)} {Px(h * scale)};background-position:{Px(-x * scale)} {Px(-y * scale)}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_editor is not null)
        {
            try
            {
                await _editor.InvokeVoidAsync("dispose");
                await _editor.DisposeAsync();
            }
            catch (JSDisconnectedException) { }
        }
        _self?.Dispose();
    }
}
