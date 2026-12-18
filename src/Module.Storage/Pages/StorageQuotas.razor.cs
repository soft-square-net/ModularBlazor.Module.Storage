using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using soft.square.net.ModularBlazor.Abstractions.Users;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>The quotas tree: limits of the tenant's units and people, the recount, the enforcement switch.</summary>
public partial class StorageQuotas : ComponentBase
{
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;
    [Inject] private IUserNameService Names { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());
    private StorageClient Api => StorageUi.Api(HttpClients);

    private QuotaTreeDto? _tree;
    private QuotaNodeDto? _editing, _dividing;
    private bool _busy;
    private string? _error, _status, _dialogError;

    private double? _amount, _userAmount;
    private string _unit = "GB", _warn = "80,95";
    private string? _userId;
    private IReadOnlyDictionary<string, string> _names = new Dictionary<string, string>();
    private QuotaMode _mode = QuotaMode.Allocated;
    private bool _borrow;
    private int _keepPercent = 20;

    protected override async Task OnInitializedAsync() => await RunAsync(LoadAsync, page: true);

    private async Task LoadAsync()
    {
        _tree = await Api.GetQuotaTreeAsync();
        // Storage only knows the names of people who have used it; ask the platform, so no row shows a user id.
        _names = await Names.ResolveAsync(_tree.Nodes.Where(n => n.Kind == QuotaKind.User).Select(n => UserIdOf(n.Scope)));
    }

    private static string UserIdOf(string scope) => scope["user:".Length..];

    private string NameOf(QuotaNodeDto n)
    {
        if (n.Kind == QuotaKind.Tenant) return L["The tenant"];
        if (n.Kind != QuotaKind.User || n.Scope.Length == 0) return n.Name;
        var id = UserIdOf(n.Scope);
        if (_names.TryGetValue(id, out var name)) return name;
        return n.Name == id ? L["Unknown user"] : n.Name;
    }

    private void CloseEdit() => _editing = null;

    /// <summary>The tenant, then the units depth first, then the units without a limit yet, then people.</summary>
    private IEnumerable<QuotaNodeDto> Rows()
    {
        if (_tree is null) yield break;
        var nodes = _tree.Nodes.ToList();
        var free = _tree.FreeUnits.Where(u => nodes.All(n => n.UnitId != u.Id))
            .Select(u => new QuotaNodeDto
            {
                Scope = $"unit:{u.Id:N}", Kind = QuotaKind.Unit, Name = u.Name, UnitId = u.Id, UnitPath = u.Path, Mode = QuotaMode.Allocated, WarnAt = "",
                CanManage = true, Exists = false,
            });
        var all = nodes.Concat(free).ToList();
        foreach (var tenant in all.Where(n => n.Kind == QuotaKind.Tenant)) yield return tenant;
        foreach (var unit in all.Where(n => n.Kind == QuotaKind.Unit).OrderBy(n => n.UnitPath, StringComparer.Ordinal)) yield return unit;
        foreach (var user in all.Where(n => n.Kind == QuotaKind.User).OrderBy(n => n.Name)) yield return user;
    }

    private static int Depth(QuotaNodeDto n) =>
        n.Kind == QuotaKind.Unit && n.UnitPath is { } p ? p.Split('/', StringSplitOptions.RemoveEmptyEntries).Length : n.Kind == QuotaKind.User ? 1 : 0;

    private List<QuotaNodeDto> Children(QuotaNodeDto parent) =>
        [.. Rows().Where(n => n.Kind == QuotaKind.Unit && n.UnitPath is { } p && parent.UnitPath is { } pp && p.StartsWith(pp + "/", StringComparison.Ordinal)
            && p.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == pp.Split('/', StringSplitOptions.RemoveEmptyEntries).Length + 1)];

    private long Share() =>
        _dividing is { Limit: { } limit } d && Children(d).Count is > 0 and var count
            ? (long)(limit * (100 - _keepPercent) / 100d / count) : 0;

    private void StartEdit(QuotaNodeDto? node)
    {
        _dialogError = null;
        _editing = node ?? new QuotaNodeDto { Scope = "", Kind = QuotaKind.User, Name = "", WarnAt = "80,95", CanManage = true };
        _userId = null;
        _mode = _editing.Mode;
        _borrow = _editing.MayBorrow;
        _warn = _editing.WarnAt;
        (_amount, _unit) = Split(_editing.Limit);
        _userAmount = _editing.DefaultUserLimit is { } d ? Math.Round(d / (1024d * 1024 * 1024), 2) : null;
    }

    private static (double?, string) Split(long? bytes) => bytes switch
    {
        null => (null, "GB"),
        { } b when b % (1024L * 1024 * 1024) == 0 => (b / (1024d * 1024 * 1024), "GB"),
        { } b => (Math.Round(b / (1024d * 1024), 2), "MB"),
    };

    private async Task SaveAsync()
    {
        if (_editing is null) return;
        if (_editing.Scope.Length == 0 && string.IsNullOrWhiteSpace(_userId)) { _dialogError = L["Choose a person."]; return; }
        var scope = _editing.Scope.Length > 0 ? _editing.Scope : $"user:{_userId!.Trim()}";
        await RunAsync(async () =>
        {
            await Api.SetQuotaAsync(new SetQuotaRequest
            {
                Scope = scope,
                Limit = _amount is { } a ? QuotaFormat.ToBytes(a, _unit) : null,
                Mode = _editing.Kind == QuotaKind.User ? QuotaMode.Allocated : _mode,
                MayBorrow = _editing.Kind != QuotaKind.User && _borrow,
                DefaultUserLimit = _editing.Kind != QuotaKind.User && _userAmount is { } u ? QuotaFormat.ToBytes(u, "GB") : null,
                WarnAt = string.IsNullOrWhiteSpace(_warn) ? null : _warn.Trim(),
                ContextUnitId = _editing.UnitId,
            });
            _editing = null;
            _status = L["Saved."];
            await LoadAsync();
        }, dialog: true);
    }

    private async Task RemoveAsync(QuotaNodeDto n) => await RunAsync(async () =>
    {
        await Api.RemoveQuotaAsync(n.Scope, n.UnitId);
        _status = L["The limits of \"{0}\" were removed.", n.Name];
        await LoadAsync();
    });

    private void StartDivide(QuotaNodeDto n) { _dividing = n; _dialogError = null; }

    private async Task DivideAsync()
    {
        if (_dividing is null) return;
        var parent = _dividing;
        var share = Share();
        await RunAsync(async () =>
        {
            foreach (var child in Children(parent))
            {
                await Api.SetQuotaAsync(new SetQuotaRequest
                {
                    Scope = child.Scope, Limit = share, Mode = child.Exists ? child.Mode : QuotaMode.Allocated, MayBorrow = child.MayBorrow,
                    DefaultUserLimit = child.DefaultUserLimit, WarnAt = string.IsNullOrWhiteSpace(child.WarnAt) ? null : child.WarnAt, ContextUnitId = child.UnitId,
                });
            }
            _dividing = null;
            _status = L["The limit was divided."];
            await LoadAsync();
        }, dialog: true);
    }

    private async Task SetEnforcingAsync(bool on) => await RunAsync(async () =>
    {
        await Api.SetQuotaEnforcingAsync(new EnforcingRequest { Enforce = on });
        _status = on ? L["Limits are now enforced."] : L["Limits are no longer enforced."];
        await LoadAsync();
    });

    private async Task SyncAsync() => await RunAsync(async () =>
    {
        var changed = await Api.SyncQuotaUnitsAsync();
        _status = L["The unit tree was read again: {0} changes.", changed];
        await LoadAsync();
    });

    private async Task ReconcileAsync(bool correct) => await RunAsync(async () =>
    {
        var run = await Api.ReconcileQuotasAsync(correct);
        _status = correct ? L["The counters were recounted and corrected."] : L["The counters were recounted: {0} differ (nothing was changed).", run.Drifted];
        await LoadAsync();
    });

    private async Task RunAsync(Func<Task> work, bool page = false, bool dialog = false)
    {
        _busy = true;
        if (dialog) _dialogError = null; else _status = null;
        try
        {
            await work();
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            var message = ex is StorageApiException { StatusCode: 403 } && page ? L["You may not manage storage quotas."].Value : StorageUi.Describe(ex, L);
            if (page) _error = message;
            else if (dialog) _dialogError = message;
            else _status = message;
        }
        finally
        {
            _busy = false;
        }
    }
}
