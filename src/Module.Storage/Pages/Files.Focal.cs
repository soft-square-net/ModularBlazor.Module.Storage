using System.Globalization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// The image editor's focal point: a click on the image sets the point every crop is cut around (16:9, 4:3, 1:1,
/// 1.91:1, 3:4), and the previews show each crop as it will be served. Saving it gives the image's renditions a new
/// version. The image is drawn at a size computed from its own (upright) size, so the click's offset is the point.
/// </summary>
public partial class Files
{
    private const double FocalBoxWidth = 640, FocalBoxHeight = 440, PreviewWidth = 132;

    private ImageInfo? _focalInfo;
    private string? _focalSrc;
    private double _focalX, _focalY;
    private bool _focalOpen, _focalBusy;

    private bool FocalChanged => _focalInfo is { } info && (Math.Abs(info.FocalX - _focalX) > 0.0005 || Math.Abs(info.FocalY - _focalY) > 0.0005);

    private async Task OpenFocalPointAsync()
    {
        if (_edited is not { } file || _focalBusy) return;
        _focalBusy = true;
        try
        {
            _focalInfo = await Api.GetImageInfoAsync(file.Id);
            _focalSrc = await LinkAsync(file.Id, inline: true);
            (_focalX, _focalY) = (_focalInfo.FocalX, _focalInfo.FocalY);
            _focalOpen = true;
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            await MudTail.ToastAsync(Describe(ex), "error");
        }
        finally
        {
            _focalBusy = false;
            StateHasChanged();
        }
    }

    private void CloseFocalPoint()
    {
        _focalOpen = false;
        _focalInfo = null;
        _focalSrc = null;
    }

    /// <summary>The image's size on screen: fitted into the box, never larger than the image.</summary>
    private (double Width, double Height) FocalBox()
    {
        if (_focalInfo is not { Width: > 0, Height: > 0 } info) return (FocalBoxWidth, FocalBoxHeight);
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
        if (_edited is not { } file || _focalBusy) return;
        _focalBusy = true;
        StateHasChanged();
        try
        {
            _focalInfo = await Api.SetFocalPointAsync(file.Id, reset ? new FocalPointRequest() : new FocalPointRequest { X = _focalX, Y = _focalY });
            (_focalX, _focalY) = (_focalInfo.FocalX, _focalInfo.FocalY);
            await MudTail.ToastAsync(reset ? L["The focal point is back in the centre."].Value : L["Focal point saved."].Value, "success");
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex)
        {
            await MudTail.ToastAsync(Describe(ex), "error");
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
        if (_focalInfo is not { Width: > 0, Height: > 0 } info || crop.Ratio <= 0) return "";
        double w = info.Width, h = info.Height;
        var cropW = Math.Min(w, Math.Round(h * crop.Ratio));
        var cropH = Math.Min(h, Math.Round(cropW / crop.Ratio));
        var x = Math.Clamp(Math.Round(_focalX * w - cropW / 2), 0, w - cropW);
        var y = Math.Clamp(Math.Round(_focalY * h - cropH / 2), 0, h - cropH);
        var scale = PreviewWidth / cropW;
        return $"inline-size:{Px(PreviewWidth)};block-size:{Px(cropH * scale)};background-image:url(\"{_focalSrc}\");" +
               $"background-size:{Px(w * scale)} {Px(h * scale)};background-position:{Px(-x * scale)} {Px(-y * scale)}";
    }
}
