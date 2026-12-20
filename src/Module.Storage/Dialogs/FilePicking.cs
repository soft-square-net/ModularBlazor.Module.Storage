using System.Text.Json;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>A chosen file, and its public address when it was listed in a public folder.</summary>
public sealed record ChosenFile(ItemDto File, string? PublicUrl);

/// <summary>
/// The picking side of the Files explorer (dialog Module.Storage/pick-files): the caller's rules (accept, single or
/// multiple, public folders only) and what is chosen. The explorer's own selection is the choice: in multiple mode it is
/// kept per place, so files chosen in one folder stay chosen while the user looks in others.
/// </summary>
public sealed class FilePicking
{
    private sealed record Seen(ItemDto File, bool InPublicFolder, string? PublicUrl);

    private readonly Dictionary<Guid, Seen> _seen = [];
    /// <summary>The files each place showed when it was last listed: what a selection there speaks about.</summary>
    private readonly Dictionary<string, HashSet<Guid>> _shown = new(StringComparer.Ordinal);
    /// <summary>The files each place held when it was last listed without a search: how a removed file is noticed.</summary>
    private readonly Dictionary<string, HashSet<Guid>> _held = new(StringComparer.Ordinal);
    private readonly List<Guid> _ids = [];

    public FilePicking(bool multiple, IReadOnlyList<string> accept, bool publicOnly, Guid? start)
    {
        Multiple = multiple;
        Accept = accept;
        PublicOnly = publicOnly;
        Start = start;
    }

    public bool Multiple { get; }
    public IReadOnlyList<string> Accept { get; }
    public bool PublicOnly { get; }
    /// <summary>The folder to open first (else My files).</summary>
    public Guid? Start { get; }

    /// <summary>The choice, or the reason shown for the selection, changed.</summary>
    public Action? Changed { get; set; }
    /// <summary>The user opened a file that can be chosen (double-click, Enter, Open): the picking is done.</summary>
    public Action? Done { get; set; }

    /// <summary>Why a selected file cannot be chosen (an English text key), or null.</summary>
    public string? Refused { get; private set; }

    /// <summary>The chosen files, in the order chosen; files that may not be chosen are never among them.</summary>
    public IReadOnlyList<ChosenFile> Chosen => _ids
        .Select(id => _seen.GetValueOrDefault(id))
        .Where(s => s is not null && Refusal(s.File, s.InPublicFolder) is null)
        .Select(s => new ChosenFile(s!.File, s.PublicUrl))
        .ToList();

    /// <summary>Why a file cannot be chosen (an English text key), or null when it can.</summary>
    public string? Refusal(ItemDto file, bool inPublicFolder)
    {
        if (file.Withdrawn is not null) return "Withdrawn: it can no longer be used.";
        if (file.Scan == ScanStatus.Infected) return "Infected: quarantined";
        if (file.Scan != ScanStatus.Clean) return "Waiting for the virus check";
        if (!Accepted(file)) return "Not a file this asks for.";
        if (PublicOnly && !inPublicFolder) return "Only files in public folders can be chosen here.";
        return null;
    }

    /// <summary>
    /// What a place lists now. <paramref name="filtered"/>: a search narrowed it, so a file that is missing is only
    /// hidden; without a search, a missing file is gone (deleted, moved) and is no longer chosen.
    /// </summary>
    public void Listed(string place, IEnumerable<(ItemDto File, bool InPublicFolder, string? PublicUrl)> files, bool filtered)
    {
        var shown = new HashSet<Guid>();
        foreach (var (file, inPublicFolder, publicUrl) in files)
        {
            _seen[file.Id] = new Seen(file, inPublicFolder, publicUrl);
            shown.Add(file.Id);
        }
        _shown[place] = shown;
        if (filtered) return;
        var gone = _held.TryGetValue(place, out var before) && _ids.RemoveAll(id => before.Contains(id) && !shown.Contains(id)) > 0;
        _held[place] = shown;
        if (gone) Changed?.Invoke();
    }

    /// <summary>The chosen files a place shows: selected again when the explorer comes back to it.</summary>
    public IReadOnlyList<Guid> ChosenIn(string place) =>
        _shown.TryGetValue(place, out var shown) ? _ids.Where(shown.Contains).ToList() : [];

    /// <summary>The explorer's selection in a place (folders among the ids are not choices).</summary>
    public void Select(string place, IReadOnlyList<Guid> ids)
    {
        var shown = _shown.GetValueOrDefault(place) ?? [];
        var selected = ids.Where(shown.Contains).ToList();
        if (!Multiple)
        {
            _ids.Clear();
            if (selected is [var only]) _ids.Add(only);
        }
        else
        {
            _ids.RemoveAll(id => shown.Contains(id) && !selected.Contains(id));
            _ids.AddRange(selected.Where(id => !_ids.Contains(id)
                && _seen.TryGetValue(id, out var s) && Refusal(s.File, s.InPublicFolder) is null));
        }
        Refused = selected.Select(id => _seen.TryGetValue(id, out var s) ? Refusal(s.File, s.InPublicFolder) : null)
            .FirstOrDefault(r => r is not null);
        Changed?.Invoke();
    }

    /// <summary>
    /// The user opened a file. True when it can be chosen: it is chosen (alone in single mode, with the others in
    /// multiple mode) and the picking is done. False: the explorer opens it as usual.
    /// </summary>
    public bool Open(Guid id)
    {
        if (!_seen.TryGetValue(id, out var s) || Refusal(s.File, s.InPublicFolder) is not null) return false;
        if (!Multiple) _ids.Clear();
        if (!_ids.Contains(id)) _ids.Add(id);
        Done?.Invoke();
        return true;
    }

    /// <summary>
    /// accept as the dialog's list (["image/*", ".pdf"]) or as the platform picker's string, like an HTML accept
    /// attribute ("image/*,.pdf").
    /// </summary>
    public static List<string> AcceptList(JsonElement? accept)
    {
        IEnumerable<string?> values = accept switch
        {
            { ValueKind: JsonValueKind.Array } list => list.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()),
            { ValueKind: JsonValueKind.String } text => (text.GetString() ?? "").Split(','),
            _ => [],
        };
        return [.. values.Select(a => a?.Trim() ?? "").Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private bool Accepted(ItemDto file)
    {
        if (Accept.Count == 0) return true;
        var type = file.ContentType ?? "";
        foreach (var a in Accept)
        {
            if (a.StartsWith('.') && file.Name.EndsWith(a, StringComparison.OrdinalIgnoreCase)) return true;
            if (a.EndsWith("/*", StringComparison.Ordinal) && type.StartsWith(a[..^1], StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(a, type, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
