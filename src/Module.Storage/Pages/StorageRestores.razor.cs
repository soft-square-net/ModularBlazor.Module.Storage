using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>Restore requests of Deep-tier files: list, and cancel one that is not ready yet.</summary>
public partial class StorageRestores : ComponentBase
{
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());
    private StorageClient Api => StorageUi.Api(HttpClients);

    private IReadOnlyList<RestoreDto>? _requests;
    private bool _activeOnly = true, _all, _busy, _canSeeAll = true;
    private string? _error, _status;

    protected override async Task OnInitializedAsync() => await LoadAsync();

    private async Task LoadAsync() => await RunAsync(async () =>
    {
        try { _requests = await Api.GetRestoresAsync(_all, _activeOnly); }
        catch (StorageApiException e) when (e.StatusCode == 403 && _all)
        {
            _canSeeAll = false; // not a lifecycle manager: only the caller's own
            _all = false;
            _requests = await Api.GetRestoresAsync(false, _activeOnly);
        }
    });

    private async Task CancelAsync(RestoreDto r) => await RunAsync(async () =>
    {
        await Api.CancelRestoreAsync(r.Id);
        _status = L["The restore request was cancelled."];
        _requests = await Api.GetRestoresAsync(_all, _activeOnly);
    });

    private async Task RunAsync(Func<Task> work)
    {
        _busy = true;
        _error = _status = null;
        try { await work(); }
        catch (AccessTokenNotAvailableException ex) { ex.Redirect(); }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException) { _error = StorageUi.Describe(ex, L); }
        finally { _busy = false; }
    }
}
