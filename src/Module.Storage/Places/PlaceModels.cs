using System.Text.Json;
using System.Text.Json.Serialization;

namespace soft.square.net.Module.Storage.Places;

/// <summary>What a place provider answers to <c>GET explorer/place</c>: the place's entry in the explorer's list and its own menu commands.</summary>
public sealed record PlaceInfo(string Id, string Name, string? Icon, bool? HasChildren, IReadOnlyList<PlaceMenuItem>? MenuItems);

/// <summary>A command of the provider's context menu. <see cref="Single"/>: only on one item.</summary>
public sealed record PlaceMenuItem(string Id, string Label, string? Icon, bool? Single);

/// <summary>A folder or a crumb of a provider's listing.</summary>
public sealed record PlaceFolder(string Id, string Name);

/// <summary>
/// One row of a provider's listing. <see cref="Commands"/> are the provider's menu commands (and the built-in "open" and
/// "download") offered on this row; every other command is hidden on it.
/// </summary>
public sealed record PlaceEntry(string Id, string Name, string Kind, long? Size, string? ContentType, DateTimeOffset? Modified, DateTimeOffset? Created,
    bool? HasChildren, string? Thumbnail, string? Icon, string? Type, string? Tooltip, IReadOnlyList<PlaceRow>? Properties, IReadOnlyList<string>? Commands)
{
    [JsonIgnore] public bool IsFolder => string.Equals(Kind, "folder", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A row of the details pane.</summary>
public sealed record PlaceRow(string Label, string Value);

/// <summary>A provider's answer to <c>GET explorer/list</c>.</summary>
public sealed record PlaceListing(PlaceFolder Folder, IReadOnlyList<PlaceFolder>? Path, IReadOnlyList<PlaceEntry> Items, IReadOnlyList<string>? Commands);

/// <summary>A node of the folder tree (<c>GET explorer/children</c>).</summary>
public sealed record PlaceNode(string Id, string Name, bool? HasChildren);

/// <summary>An item the explorer sent with a command, with its id as the provider knows it.</summary>
public sealed record PlaceItemRef(string Id, string Name, string Kind);

/// <summary>The command sent to the provider (<c>POST explorer/command</c>).</summary>
public sealed record PlaceCommandRequest(string Command, string? FolderId, IReadOnlyList<PlaceItemRef> Items, JsonElement? Args);

/// <summary>
/// What a command did: <see cref="Open"/> a link in a new window (a presigned download; <see cref="Opens"/> one window per file when several were chosen), a <see cref="Toast"/>, refresh the
/// folder.
/// </summary>
public sealed record PlaceCommandResult(bool? Refresh, string? Open, PlaceToast? Toast, PlaceAsk? Ask = null, IReadOnlyList<string>? Opens = null);

/// <summary>
/// The command needs the user first (a folder to choose, a reason to write): open this module dialog; when it closes with a result,
/// the same command is sent again with the dialog's data as <c>args</c>. Cancelled: nothing more happens.
/// </summary>
public sealed record PlaceAsk(string Dialog, JsonElement? Parameters, string? Title);

public sealed record PlaceToast(string Text, string? Kind);

/// <summary>A module that contributes a place: its key (the route name) and the API base of its answers.</summary>
public sealed record PlaceProvider(string ModuleId, string Key)
{
    public string Base => $"api/{Key}/explorer";

    /// <summary>The provider of a dialog id ("Module.Archiving/central-archive" → key "archiving").</summary>
    public static PlaceProvider? From(string dialogId)
    {
        var module = dialogId.Split('/', 2)[0];
        var name = module.StartsWith("Module.", StringComparison.OrdinalIgnoreCase) ? module[7..] : module;
        return name.Length == 0 ? null : new PlaceProvider(module, name.ToLowerInvariant());
    }
}
