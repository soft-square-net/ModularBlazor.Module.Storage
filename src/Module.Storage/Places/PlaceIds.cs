namespace soft.square.net.Module.Storage.Places;

/// <summary>
/// The ids the explorer holds for a provider's place are the provider's own, prefixed by its key ("archiving~c:5e1…"), so
/// the page knows where a request goes, whatever the provider's ids look like, and Storage's own ids (guids, "recycle-bin")
/// never meet them. Providers never see the prefix.
/// </summary>
public static class PlaceIds
{
    public const char Separator = '~';

    public static string Wrap(string key, string id) => key + Separator + id;

    /// <summary>The provider key and the provider's own id, or null for an id that is Storage's.</summary>
    public static (string Key, string Id)? Unwrap(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var at = id.IndexOf(Separator);
        return at > 0 && at < id.Length - 1 ? (id[..at], id[(at + 1)..]) : null;
    }
}

/// <summary>What the explorer's menu hides, so a provider's rows are read-only and Storage's rows never show a provider's commands.</summary>
public static class PlaceDeny
{
    /// <summary>Storage's commands that change files; refused on every provider row (a provider is read-only here: its commands do the changing).</summary>
    public static readonly string[] OnRows =
    [
        "rename", "cut", "copy", "moveTo", "copyTo", "share", "edit", "security", "versions", "delete", "restore", "emptyBin",
    ];

    /// <summary>Storage's commands that change the open folder; refused in a provider's folder.</summary>
    public static readonly string[] OnFolder =
        ["newFolder", "upload", "paste", "moveTo", "copyTo", "security", "restore", "emptyBin", .. Documents.BlankDocuments.MenuIds];

    /// <summary>The built-in commands a provider answers itself: hidden on a row unless the row lists them.</summary>
    public static readonly string[] Answered = ["open", "download"];
}
