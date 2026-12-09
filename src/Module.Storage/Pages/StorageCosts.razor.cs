using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>The monthly cost report and the price table (placeholders until the tenant enters its own).</summary>
public partial class StorageCosts : ComponentBase
{
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());
    private StorageClient Api => StorageUi.Api(HttpClients);

    private DateTime _monthDate = new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
    private string _month => _monthDate.ToString("yyyy-MM");
    private string _by = "tenant", _currency = "USD";
    private CostReportDto? _report;
    private PriceTableDto? _prices;
    private List<PriceInput> _rows = [];
    private bool _busy, _canEdit = true;
    private string? _error, _status;

    protected override async Task OnInitializedAsync() => await RunAsync(async () =>
    {
        await LoadPricesAsync();
        await LoadReportAsync();
    });

    private async Task LoadReportAsync() => await RunAsync(async () => _report = await Api.GetCostReportAsync(_month, _by));

    private async Task LoadPricesAsync()
    {
        try
        {
            _prices = await Api.GetPricesAsync();
            _currency = _prices.Currency;
            _rows = [.. _prices.Prices.Select(p => new PriceInput
            {
                Provider = p.Provider, Tier = p.Tier, StoragePerGbMonth = p.StoragePerGbMonth, RestoreBulkPerGb = p.RestoreBulkPerGb,
                RestoreStandardPerGb = p.RestoreStandardPerGb, RestoreExpeditedPerGb = p.RestoreExpeditedPerGb, RestoreRequestsPer1000 = p.RestoreRequestsPer1000, Note = p.Note,
            })];
        }
        catch (StorageApiException e) when (e.StatusCode == 403)
        {
            _prices = null; // the report is for lifecycle managers, the table for admins: whoever may not read it is not shown it
        }
    }

    private PriceDto? Source(string provider, StorageTier tier) => _prices?.Prices.FirstOrDefault(p => p.Provider == provider && p.Tier == tier);

    private bool RestoreOf(string provider, StorageTier tier) =>
        _prices?.Providers.FirstOrDefault(p => p.Provider == provider)?.Tiers.FirstOrDefault(t => t.Tier == tier)?.NeedsRestore ?? false;

    private async Task SavePricesAsync() => await RunAsync(async () =>
    {
        _prices = await Api.SetPricesAsync(new SetPricesRequest { Currency = _currency.Trim().ToUpperInvariant(), Prices = _rows });
        await LoadPricesAsync();
        _status = L["Prices saved."];
        await LoadReportAsync();
    });

    private async Task ResetAsync(PriceInput row) => await RunAsync(async () =>
    {
        await Api.ResetPriceAsync(row.Provider, row.Tier);
        await LoadPricesAsync();
        _status = L["The row uses the placeholder again."];
        await LoadReportAsync();
    });

    private async Task SnapshotAsync() => await RunAsync(async () =>
    {
        var taken = await Api.TakeUsageSnapshotAsync();
        _status = taken ? L["Today's usage was recorded."] : L["Nothing was recorded (snapshots are turned off)."];
        await LoadReportAsync();
    });

    private async Task RunAsync(Func<Task> work)
    {
        _busy = true;
        _error = _status = null;
        try { await work(); }
        catch (AccessTokenNotAvailableException ex) { ex.Redirect(); }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            _error = ex is StorageApiException { StatusCode: 403 } ? L["You may not see storage costs."].Value : StorageUi.Describe(ex, L);
        }
        finally { _busy = false; }
    }
}
