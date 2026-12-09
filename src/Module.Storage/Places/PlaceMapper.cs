namespace soft.square.net.Module.Storage.Places;

/// <summary>
/// A provider's answers as the explorer wants them: ids prefixed (<see cref="PlaceIds"/>), the deny lists that make the rows
/// read-only (<see cref="PlaceDeny"/>) and hide the provider's commands where the row does not list them.
/// </summary>
public static class PlaceMapper
{
    /// <summary>The command ids the explorer holds: the provider's own ("request-access") prefixed; the built-in "open" and "download" as they are.</summary>
    public static string MenuId(string key, string command) => Array.IndexOf(PlaceDeny.Answered, command) >= 0 ? command : PlaceIds.Wrap(key, command);

    private static HashSet<string> Allowed(string key, IReadOnlyList<string>? commands) =>
        (commands ?? []).Select(c => MenuId(key, c)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// <paramref name="providerMenu"/> are this provider's menu ids as the explorer holds them; <paramref name="storageMenu"/> every
    /// command that belongs to Storage or to another provider, hidden on these rows.
    /// </summary>
    public static object Entry(string key, PlaceEntry e, IReadOnlyCollection<string> providerMenu, IEnumerable<string> storageMenu)
    {
        var allowed = Allowed(key, e.Commands);
        var deny = PlaceDeny.OnRows
            .Concat(storageMenu)
            .Concat(providerMenu.Where(id => !allowed.Contains(id)))
            .Concat(PlaceDeny.Answered.Where(id => !allowed.Contains(id)))
            .Distinct().ToArray();
        return new
        {
            id = PlaceIds.Wrap(key, e.Id),
            name = e.Name,
            kind = e.IsFolder ? "folder" : "file",
            modified = e.Modified,
            created = e.Created,
            size = e.IsFolder ? null : e.Size,
            contentType = e.ContentType,
            hasChildren = e.HasChildren,
            thumbnail = e.Thumbnail,
            icon = e.Icon,
            type = e.Type,
            tooltip = e.Tooltip,
            properties = e.Properties is { Count: > 0 } rows ? rows.Where(r => !string.IsNullOrWhiteSpace(r.Value)).Select(r => new { label = r.Label, value = r.Value }).ToArray() : null,
            deny,
        };
    }

    public static object Listing(string key, PlaceListing l, IReadOnlyCollection<string> providerMenu, IEnumerable<string> storageMenu)
    {
        var storage = storageMenu.ToArray();
        // MudTail hides a menu entry that the open folder's deny list names, whatever the row says: so a command that any row of the
        // folder lists is not denied on the folder (each row denies the commands it does not list itself).
        var folderAllowed = Allowed(key, l.Commands);
        foreach (var item in l.Items) folderAllowed.UnionWith(Allowed(key, item.Commands));
        return new
        {
            folder = new
            {
                id = PlaceIds.Wrap(key, l.Folder.Id), name = l.Folder.Name, kind = "folder", @virtual = true,
                deny = PlaceDeny.OnFolder.Concat(storage).Concat(providerMenu.Where(id => !folderAllowed.Contains(id))).Distinct().ToArray(),
            },
            path = (l.Path is { Count: > 0 } path ? path : [l.Folder]).Select(c => new { id = PlaceIds.Wrap(key, c.Id), name = c.Name }).ToArray(),
            items = l.Items.Select(i => Entry(key, i, providerMenu, storage)).ToList(),
        };
    }

    public static object Node(string key, PlaceNode n) => new { id = PlaceIds.Wrap(key, n.Id), name = n.Name, hasChildren = n.HasChildren ?? false };
}
