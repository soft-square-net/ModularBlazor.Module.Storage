using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>The Security dialog (the item's access list) for the selected item, or the open folder.</summary>
public partial class Files
{
    private sealed record SecurityTarget(Guid Id, string Name, bool IsFolder, int Rights);

    private SecurityTarget? _securityOf;

    /// <summary>Opens Security for the selected item, or the open folder when nothing is selected.</summary>
    private async Task ShowSecurityAsync(Picked item)
    {
        var detail = await Api.GetItemAsync(item.Id);
        _securityOf = new SecurityTarget(item.Id, NameOf(detail.Item), detail.Item.Kind == ItemKind.Folder, detail.Item.Rights);
        StateHasChanged();
    }

    private void CloseSecurity() => _securityOf = null;

    /// <summary>The page's names for its own places; other folders by their name.</summary>
    private string FolderDisplayName(Guid id, string name) =>
        _roots is null ? name
        : id == _roots.Home.Id ? L["My files"].Value
        : id == _roots.Files.Id ? L["Files"].Value
        : id == _roots.Home.ParentId ? L["Users"].Value
        : name;

    private Task SecurityChangedAsync() => CallAsync("refresh");
}
