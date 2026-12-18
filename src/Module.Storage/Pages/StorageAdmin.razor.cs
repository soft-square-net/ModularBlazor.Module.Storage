using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>The platform admin's page over Storage's connections, buckets and tenants' placements (<c>/admin/...</c>).</summary>
public partial class StorageAdmin : ComponentBase
{
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());
    private StorageClient Api => StorageUi.Api(HttpClients);

    private string _tab = "connections";
    private IReadOnlyList<ConnectionDto>? _connections;
    private readonly Dictionary<string, ConnectionTestDto> _tests = new(StringComparer.OrdinalIgnoreCase);
    private ConnectionDto? _selected;
    private IReadOnlyList<BucketDto>? _buckets;
    private string? _newBucket;
    private BucketDto? _deleting;
    private BucketAccessDto? _access;
    private bool _wantPublic;
    private string? _confirm;
    private string? _origins;
    private IReadOnlyList<PlacementDto>? _tenants;
    private PlacementDto? _editing;
    private string? _pConnection, _pBucket, _pPrefix;
    private double? _pQuotaGb;
    private IReadOnlyList<BucketDto>? _pBuckets;
    private PlacementDto? _moving;
    private MoveDto? _move;
    private string _moveSource = "*";
    private bool _keepOld;
    private CancellationTokenSource? _poll;
    private bool _busy;
    private string? _error, _status, _dialogError;

    private const double Gb = 1024d * 1024 * 1024;

    protected override async Task OnInitializedAsync()
    {
        await RunAsync(async () => _connections = await Api.ListConnectionsAsync(), page: true);
    }

    private string? SelectedKind => _connections?.FirstOrDefault(c => c.Name == _pConnection)?.Kind;

    private async Task TestAsync(ConnectionDto connection) =>
        await RunAsync(async () => _tests[connection.Name] = await Api.TestConnectionAsync(connection.Name));

    private async Task SelectAsync(ConnectionDto connection)
    {
        _selected = connection;
        _buckets = null;
        await RunAsync(async () => _buckets = await Api.ListBucketsAsync(connection.Name));
    }

    private async Task CreateBucketAsync()
    {
        if (_selected is not { } selected || string.IsNullOrWhiteSpace(_newBucket)) return;
        var name = _newBucket.Trim();
        await RunAsync(async () =>
        {
            await Api.CreateBucketAsync(selected.Name, new CreateBucketRequest { Name = name });
            _newBucket = null;
            _status = L["The bucket \"{0}\" was created.", name];
            _buckets = await Api.ListBucketsAsync(selected.Name);
        });
    }

    private async Task DeleteBucketAsync()
    {
        if (_selected is not { } selected || _deleting is not { } bucket) return;
        await RunAsync(async () =>
        {
            await Api.DeleteBucketAsync(selected.Name, bucket.Name);
            _status = L["The bucket \"{0}\" was deleted.", bucket.Name];
            _buckets = await Api.ListBucketsAsync(selected.Name);
        });
        _deleting = null;
    }

    private async Task OpenAccessAsync(BucketDto bucket)
    {
        if (_selected is not { } selected) return;
        _dialogError = null;
        await RunAsync(async () => Show(await Api.GetBucketAccessAsync(selected.Name, bucket.Name)));
    }

    private void Show(BucketAccessDto access)
    {
        _access = access;
        _wantPublic = access.Access == BucketAccess.PublicRead;
        _confirm = null;
        _origins = string.Join('\n', access.CorsOrigins);
    }

    private void CloseAccess() => _access = null;

    private async Task SaveAccessAsync()
    {
        if (_access is not { } access) return;
        await RunAsync(async () => Show(await Api.SetBucketAccessAsync(access.Connection, access.Bucket, new SetBucketAccessRequest
        {
            Access = _wantPublic ? BucketAccess.PublicRead : BucketAccess.Private,
            Confirm = _wantPublic ? _confirm : null
        })), dialog: true);
    }

    private async Task SaveCorsAsync()
    {
        if (_access is not { } access) return;
        var origins = (_origins ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        await RunAsync(async () => Show(await Api.SetBucketCorsAsync(access.Connection, access.Bucket, new SetBucketCorsRequest { Origins = origins })),
            dialog: true);
    }

    private void AddThisSite()
    {
        var origin = new Uri(Navigation.BaseUri).GetLeftPart(UriPartial.Authority);
        var lines = (_origins ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (!lines.Contains(origin, StringComparer.OrdinalIgnoreCase)) lines.Add(origin);
        _origins = string.Join('\n', lines);
    }

    private async Task ShowTenantsAsync()
    {
        _tab = "tenants";
        if (_tenants is null) await LoadTenantsAsync();
    }

    private Task LoadTenantsAsync() => RunAsync(async () => _tenants = await Api.ListTenantPlacementsAsync());

    private async Task EditPlacementAsync(PlacementDto tenant)
    {
        _editing = tenant;
        _dialogError = null;
        _pConnection = tenant.Own?.Connection;
        _pBucket = tenant.Own?.Bucket;
        _pPrefix = tenant.Own?.Prefix;
        _pQuotaGb = tenant.Own?.Quota is { } q ? Math.Round(q / Gb, 2) : null;
        await LoadPlacementBucketsAsync();
    }

    private async Task ConnectionChangedAsync(ChangeEventArgs e)
    {
        _pConnection = e.Value?.ToString() is { Length: > 0 } name ? name : null;
        _pBucket = null;
        await LoadPlacementBucketsAsync();
    }

    private async Task LoadPlacementBucketsAsync()
    {
        _pBuckets = null;
        if (_pConnection is null || SelectedKind is "Disk" or null) return;
        try { _pBuckets = await Api.ListBucketsAsync(_pConnection); }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException) { _dialogError = StorageUi.Describe(ex, L); }
    }

    private async Task SavePlacementAsync()
    {
        if (_editing is not { } editing) return;
        long? quota = _pQuotaGb is { } gb ? (long)Math.Round(gb * Gb) : null;
        await RunAsync(async () =>
        {
            await Api.SetTenantPlacementAsync(editing.TenantId, new SetPlacementRequest
            {
                Connection = _pConnection, Bucket = SelectedKind == "Disk" ? null : _pBucket, Prefix = SelectedKind == "Disk" ? null : _pPrefix, Quota = quota
            });
            _editing = null;
            _status = L["Saved: new files of \"{0}\" go to the new place.", editing.TenantId];
            _tenants = await Api.ListTenantPlacementsAsync();
            _connections = await Api.ListConnectionsAsync();
        }, dialog: true);
    }

    private async Task ResetPlacementAsync()
    {
        if (_editing is not { } editing) return;
        await RunAsync(async () =>
        {
            await Api.SetTenantPlacementAsync(editing.TenantId, new SetPlacementRequest());
            _editing = null;
            _status = L["\"{0}\" uses the host settings again.", editing.TenantId];
            _tenants = await Api.ListTenantPlacementsAsync();
        }, dialog: true);
    }

    private async Task OpenMoveAsync(PlacementDto tenant)
    {
        _moving = tenant;
        _move = null;
        _moveSource = "*";
        _keepOld = false;
        _dialogError = null;
        await RunAsync(async () => _move = await Api.GetTenantMoveAsync(tenant.TenantId), dialog: true);
        if (_move is null) { _moving = null; return; }
        Poll();
    }

    private async Task StartMoveAsync()
    {
        if (_moving is not { } tenant) return;
        await RunAsync(async () =>
        {
            _move = await Api.StartTenantMoveAsync(tenant.TenantId, new StartMoveRequest { Source = _moveSource == "*" ? null : _moveSource, KeepOldCopies = _keepOld });
            _tenants = await Api.ListTenantPlacementsAsync();
        }, dialog: true);
        Poll();
    }

    private async Task ControlMoveAsync(MoveAction action)
    {
        if (_moving is not { } tenant) return;
        await RunAsync(async () => _move = action switch
        {
            MoveAction.Pause => await Api.PauseTenantMoveAsync(tenant.TenantId),
            MoveAction.Resume => await Api.ResumeTenantMoveAsync(tenant.TenantId),
            _ => await Api.CancelTenantMoveAsync(tenant.TenantId)
        }, dialog: true);
        Poll();
    }

    private enum MoveAction { Pause, Resume, Cancel }

    private void CloseMove()
    {
        StopPolling();
        _moving = null;
        _move = null;
        _dialogError = null;
        _ = RefreshTenantsAsync();
    }

    private async Task RefreshTenantsAsync()
    {
        try { _tenants = await Api.ListTenantPlacementsAsync(); await InvokeAsync(StateHasChanged); }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException) { /* the table refreshes on the next visit */ }
    }

    /// <summary>While the move runs, ask for its progress every few seconds.</summary>
    private void Poll()
    {
        StopPolling();
        if (_move?.Job is not { Status: MoveStatus.Running }) return;
        var source = _poll = new CancellationTokenSource();
        _ = PollAsync(source.Token);
    }

    private async Task PollAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_moving is not { } tenant || _busy) continue;
                try { _move = await Api.GetTenantMoveAsync(tenant.TenantId, ct); }
                catch (Exception ex) when (ex is StorageApiException or HttpRequestException) { continue; }
                await InvokeAsync(StateHasChanged);
                if (_move?.Job is not { Status: MoveStatus.Running }) { await RefreshTenantsAsync(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void StopPolling()
    {
        _poll?.Cancel();
        _poll?.Dispose();
        _poll = null;
    }

    public void Dispose() => StopPolling();

    private string StatusText(MoveStatus status) => status switch
    {
        MoveStatus.Running => L["Moving"],
        MoveStatus.Paused => L["Paused"],
        MoveStatus.Completed => L["Done"],
        MoveStatus.Cancelled => L["Cancelled"],
        _ => L["Stopped (failed)"]
    };

    private string LastText(MoveJobDto job) =>
        L["The last move: {0} ({1} of {2} files), {3}.", StatusText(job.Status), job.Moved, job.Total, (job.FinishedAt ?? job.UpdatedAt).ToLocalTime().ToString("g")];

    private string TierText(string tier) => tier switch
    {
        "Hot" => L["Current files"],
        "Cool" => L["Cool tier"],
        "Archive" => L["Archive tier"],
        _ => tier
    };

    /// <summary>"connection|bucket|prefix" as "connection / bucket / prefix"; "" is the module's disk.</summary>
    private string LocationText(string location) =>
        location.Length == 0 ? L["The module's disk"].Value : string.Join(" / ", location.Split('|').Where(part => part.Length > 0));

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
            var message = ex is StorageApiException { StatusCode: 403 } && page
                ? L["Only platform admins manage Storage's connections and buckets."].Value
                : StorageUi.Describe(ex, L);
            if (page) _error = message;
            else if (dialog) _dialogError = message;
            else _status = message;
        }
        finally
        {
            _busy = false;
        }
    }

    private string KindText(string kind) => kind switch
    {
        "S3" => L["S3 (MinIO, Amazon S3)"],
        "Folder" => L["Folder"],
        "Disk" => L["The module's disk"],
        _ => kind
    };

    private string AccessText(BucketAccess access) => access switch
    {
        BucketAccess.Private => L["Private"],
        BucketAccess.PublicRead => L["Public-read"],
        _ => L["Custom policy"]
    };

    private string UsedBy(IReadOnlyList<string>? users) => users is { Count: > 0 }
        ? string.Join(L[", "].Value, users.Select(u => u == "default" ? L["default"].Value : u.Replace("tenant ", L["tenant "].Value)
            .Replace(" (cool tier)", L[" (cool tier)"].Value).Replace(" (archive tier)", L[" (archive tier)"].Value)))
        : "—";

    private string UsageText(PlacementDto p) => p.Quota is { } quota
        ? L["{0} of {1}", Size(p.Used), Size(quota)]
        : L["{0} (no limit)", Size(p.Used)];

    internal static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return Bidi.Isolate($"{value.ToString(unit == 0 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture)} {units[unit]}");
    }
}
