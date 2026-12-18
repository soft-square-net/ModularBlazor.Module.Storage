using Microsoft.Extensions.Localization;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// The quota strip under the explorer: the bars of the folder being listed (the caller's own, the unit the folder is
/// charged to and the units above it, the tenant), and for who manages quotas, binding the folder to a unit.
/// </summary>
public partial class Files
{
    private QuotaStatus? _quota;
    private Guid? _quotaFolder;
    private bool _binding, _bindBusy;
    private IReadOnlyList<QuotaNodeDto> _bindUnits = [];
    private string _bindUnit = "";
    private string? _bindError;

    /// <summary>Reads the bars for the folder just listed, without holding the listing back.</summary>
    private void LoadQuota(Guid folderId)
    {
        _quotaFolder = folderId;
        _ = LoadQuotaAsync(folderId);
    }

    private async Task LoadQuotaAsync(Guid folderId)
    {
        try
        {
            var status = await Api.GetQuotaStatusAsync(folderId);
            if (_quotaFolder != folderId) return;
            _quota = status;
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            _quota = null; // the strip is a courtesy: a failure here never stops the listing
        }
        await InvokeAsync(StateHasChanged);
    }

    private async Task StartBindAsync()
    {
        _binding = true;
        _bindError = null;
        try
        {
            var tree = await Api.GetQuotaTreeAsync();
            _bindUnits = [.. tree.Nodes.Where(n => n.Kind == QuotaKind.Unit && n.CanManage)
                .Concat(tree.FreeUnits.Select(u => new QuotaNodeDto { Scope = $"unit:{u.Id:N}", Kind = QuotaKind.Unit, Name = u.Name, UnitId = u.Id, UnitPath = u.Path }))
                .OrderBy(n => n.UnitPath, StringComparer.Ordinal)];
            _bindUnit = _quota?.UnitId?.ToString() ?? "";
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            _bindError = Describe(ex);
        }
    }

    private async Task BindAsync(bool unbind)
    {
        if (_quotaFolder is not { } folder) return;
        _bindBusy = true;
        _bindError = null;
        try
        {
            await Api.BindFolderUnitAsync(folder, new BindUnitRequest { UnitId = unbind || !Guid.TryParse(_bindUnit, out var unit) ? null : unit });
            _binding = false;
            await LoadQuotaAsync(folder);
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            _bindError = Describe(ex);
        }
        finally
        {
            _bindBusy = false;
        }
    }

    /// <summary>
    /// A bar's name: the tenant's, and the caller's when it has no name of its own, are words of the interface, in the
    /// reader's language; a unit's or a person's name is data and stays as it is.
    /// </summary>
    internal static string BarName(QuotaBar bar, IStringLocalizer L) => bar.Kind switch
    {
        QuotaKind.Tenant => L["The tenant"],
        QuotaKind.User when bar.Name.Length == 0 => L["You"],
        _ => bar.Name,
    };

    private static string BarText(QuotaBar bar) =>
        bar.Limit is { } limit ? $"{QuotaFormat.Size(bar.Used + bar.Pending)} / {QuotaFormat.Size(limit)}" : QuotaFormat.Size(bar.Used + bar.Pending);
}
