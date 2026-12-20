using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// The explorer inside the file picker: the same page, with everything it offers, plus the choice (see
/// <see cref="FilePicking"/>). The dialog that hosts it draws the Choose and Cancel buttons.
/// </summary>
public partial class Files
{
    /// <summary>Set by the picker dialog; null on the Files page.</summary>
    [Parameter] public FilePicking? Picking { get; set; }

    /// <summary>Selection events are handled one after another, in the order the explorer raised them.</summary>
    private Task _selecting = Task.CompletedTask;

    /// <summary>The chosen files of the place being listed, to select again once the explorer shows it.</summary>
    private (string Place, IReadOnlyList<Guid> Ids)? _reselect;

    /// <summary>
    /// Asked before the listing is answered: showing it, the explorer reports an empty selection, which unchooses what is
    /// there until it is selected again.
    /// </summary>
    private void RememberChosen(string? place) =>
        _reselect = place is not null && Picking is { Multiple: true } && Picking.ChosenIn(place) is { Count: > 0 } ids ? (place, ids) : null;

    private async Task ReselectAsync(string? place)
    {
        if (_reselect is not { } chosen || chosen.Place != place) return;
        _reselect = null;
        await CallAsync("select", (object)chosen.Ids.Select(i => i.ToString()).ToArray());
    }

    private void SelectionChanged(JsonElement ids)
    {
        if (Picking is null || ids.ValueKind != JsonValueKind.Array) return;
        var selected = ids.EnumerateArray()
            .Select(i => Guid.TryParse(i.GetString(), out var id) ? id : (Guid?)null).OfType<Guid>().ToList();
        _selecting = ApplyAfterAsync(_selecting, selected);
    }

    private async Task ApplyAfterAsync(Task before, IReadOnlyList<Guid> selected)
    {
        await before;
        try
        {
            // The open place is the explorer's to say: a tab switch shows another folder without listing it.
            var explorer = await _created.Task;
            var state = await explorer.InvokeAsync<JsonElement>("getState");
            if (_disposed || Text(state.GetProperty("location"), "id") is not { } place) return;
            Picking!.Select(place, selected);
        }
        catch (TaskCanceledException) { }
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Tells the picking what a listed place shows.</summary>
    private void Offer(string place, IEnumerable<ItemDto> items, bool inPublicFolder, bool filtered) =>
        Picking?.Listed(place, items.Where(i => i.Kind == ItemKind.File)
            .Select(i => (i, inPublicFolder, inPublicFolder ? PublicAddress(i) : null)), filtered);

    /// <summary>A file's stable address in a public folder (the API's anonymous GET /public/{tenant}/{id}/{name}).</summary>
    private string? PublicAddress(ItemDto file)
    {
        if (_roots is not { TenantId: { Length: > 0 } tenant }) return null;
        var gateway = HttpClients.CreateClient(HttpClientNames.WebApi).BaseAddress?.ToString() ?? "/";
        if (!gateway.EndsWith('/')) gateway += "/";
        return $"{gateway}api/storage/public/{Uri.EscapeDataString(tenant)}/{file.Id}/{Uri.EscapeDataString(file.Name)}";
    }

    /// <summary>Why a listed file cannot be chosen here, in the user's language; null on the Files page.</summary>
    private string? NotChoosable(ItemDto item, bool inPublicFolder) =>
        item.Kind == ItemKind.File && Picking?.Refusal(item, inPublicFolder) is { } why ? L[why].Value : null;
}
