using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>Withdraw a file (or one version) and reinstate it, through Storage's API (MD3a).</summary>
public partial class WithdrawDialog : ComponentBase
{
    internal static readonly string[] Reasons = ["legal", "rights", "editorial"];

    [CascadingParameter] public IDialogReference Dialog { get; set; } = default!;
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());

    private Guid _id;
    private string _name = "";
    private bool _loading = true;
    private bool _busy;
    private bool _changed;
    private string? _error;
    private string _scope = "";
    private string _reason = "rights";
    private string? _note;
    private IReadOnlyList<VersionDto> _versions = [];
    private List<WithdrawalDto> _active = [];
    private List<WithdrawalDto> _history = [];
    private bool _wholeFileWithdrawn;

    private StorageClient Api => StorageUi.Api(HttpClients);

    protected override async Task OnInitializedAsync()
    {
        var parameters = Dialog.GetParameters<OpenWithParameters>();
        if (parameters?.File is not { } file || !Guid.TryParse(file.Id, out _id))
        {
            _error = L["No file was given."];
            _loading = false;
            return;
        }
        _name = file.Name;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            var detail = await Api.GetItemAsync(_id);
            _name = detail.Item.Name;
            _versions = detail.Versions.ToList();
            _history = (await Api.GetWithdrawalsAsync(_id)).ToList();
            _active = _history.Where(w => w.ReinstatedAt is null).ToList();
            _wholeFileWithdrawn = _active.Any(w => w.Version is null);
            if (_scope.Length > 0 && !_versions.Any(v => v.Number.ToString() == _scope && v.Withdrawn is null)) _scope = "";
        }
        catch (AccessTokenNotAvailableException ex) { ex.Redirect(); }
        catch (Exception ex) { _error = StorageUi.Describe(ex, L); }
        finally { _loading = false; }
    }

    private async Task WithdrawAsync()
    {
        _busy = true;
        _error = null;
        try
        {
            await Api.WithdrawAsync(_id, new WithdrawRequest
            {
                Version = int.TryParse(_scope, out var v) ? v : null,
                Reason = _reason,
                Note = string.IsNullOrWhiteSpace(_note) ? null : _note.Trim(),
            });
            _changed = true;
            _note = null;
            await LoadAsync();
        }
        catch (AccessTokenNotAvailableException ex) { ex.Redirect(); }
        catch (Exception ex) { _error = StorageUi.Describe(ex, L); }
        finally { _busy = false; }
    }

    private async Task ReinstateAsync(WithdrawalDto withdrawal)
    {
        _busy = true;
        _error = null;
        try
        {
            await Api.ReinstateAsync(_id, new ReinstateRequest { Version = withdrawal.Version });
            _changed = true;
            await LoadAsync();
        }
        catch (AccessTokenNotAvailableException ex) { ex.Redirect(); }
        catch (Exception ex) { _error = StorageUi.Describe(ex, L); }
        finally { _busy = false; }
    }

    private string Scope(WithdrawalDto w) => w.Version is { } v ? L["Version {0}", v].Value : L["Whole file"].Value;

    private string ReasonText(string reason) => reason switch
    {
        "legal" => L["Legal"].Value,
        "rights" => L["Rights"].Value,
        _ => L["Editorial"].Value,
    };

    private void Close()
    {
        if (_changed) Dialog.Close(new OpenWithResult(true));
        else Dialog.Cancel();
    }
}
