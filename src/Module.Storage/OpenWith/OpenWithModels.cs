using System.Globalization;
using System.Text.Json.Serialization;

namespace soft.square.net.Module.Storage.OpenWith;

// The platform's "open with" types (FileVerbs, FileHandlerInfo, FileRef, FileHandlerParameters, FileHandlerResult in
// ModularBlazor.Abstractions / Share.All, Platform preview.21+), as this module sees them while it builds on an older
// platform package. They travel as the same JSON. When the module moves to preview.21+, replace them with the platform's
// own and HostFileHandlers with an injected IFileHandlers.

/// <summary>What a handler does with a file (the platform's FileVerbs).</summary>
public static class OpenWithVerbs
{
    public const string View = "view";
    public const string Edit = "edit";
    public const string Describe = "describe";

    private static readonly string[] Order = [View, Edit, Describe];

    /// <summary>The verb's place in a menu: View, Edit, Describe, then anything else.</summary>
    public static int Rank(string? verb)
    {
        var i = Array.IndexOf(Order, verb?.ToLowerInvariant());
        return i < 0 ? Order.Length : i;
    }
}

/// <summary>
/// A file handler (the platform's FileHandlerInfo), plus <see cref="Legacy"/>: an Explorer extension of the older kind
/// (a dialog providing <c>storage:file-action</c>), shown through the same menu.
/// </summary>
public sealed record OpenWithHandler(
    string Id,
    string Title,
    string Dialog,
    string Verb,
    IReadOnlyList<string>? MimeTypes = null,
    IReadOnlyList<string>? Extensions = null,
    IReadOnlyList<string>? Permissions = null,
    string? Icon = null,
    int Priority = 0,
    IReadOnlyDictionary<string, string>? Titles = null,
    bool Multiple = false)
{
    /// <summary>A <c>storage:file-action</c> dialog: opened with <c>{ ids, folderId }</c>, not the handler parameters.</summary>
    [JsonIgnore]
    public bool Legacy { get; init; }

    [JsonIgnore]
    public string ModuleId => Id.Split(':', 2)[0];

    /// <summary>The label in the current UI culture (ar-EG, then ar), else <see cref="Title"/>.</summary>
    [JsonIgnore]
    public string LocalTitle
    {
        get
        {
            if (Titles is { Count: > 0 })
                for (var c = CultureInfo.CurrentUICulture; !string.IsNullOrEmpty(c.Name); c = c.Parent)
                    if (Titles.TryGetValue(c.Name, out var title) && !string.IsNullOrWhiteSpace(title)) return title;
            return Title;
        }
    }

    /// <summary>Whether the handler takes a file of this MIME type or name (the platform's rule).</summary>
    public bool Matches(string? mimeType, string? fileName)
    {
        var mime = NormalizeMime(mimeType);
        if (mime is not null && MimeTypes is { Count: > 0 } types)
        {
            var slash = mime.IndexOf('/');
            foreach (var t in types)
            {
                if (t == "*/*" || t == mime) return true;
                if (t.EndsWith("/*", StringComparison.Ordinal) && slash > 0 && t.Length == slash + 2
                    && string.CompareOrdinal(t, 0, mime, 0, slash + 1) == 0) return true;
            }
        }
        if (Extension(fileName) is { } ext && Extensions is { Count: > 0 } exts)
            foreach (var e in exts)
                if (string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static string? NormalizeMime(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType)) return null;
        var semicolon = mimeType.IndexOf(';');
        return (semicolon >= 0 ? mimeType[..semicolon] : mimeType).Trim().ToLowerInvariant();
    }

    /// <summary>".png" from "photo.final.PNG"; null when the name has no extension.</summary>
    public static string? Extension(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var name = fileName[(fileName.LastIndexOfAny(['/', '\\']) + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[dot..].ToLowerInvariant() : null;
    }
}

/// <summary>A file a handler opens (the platform's FileRef; the same JSON).</summary>
public sealed record OpenWithFile(string Id, string Name, string? MimeType = null, long? Size = null, string? Version = null,
    string Source = "storage");

/// <summary>What a handler's dialog is opened with (the platform's FileHandlerParameters).</summary>
public sealed record OpenWithParameters(OpenWithFile File, string Verb, IReadOnlyList<OpenWithFile>? Files = null)
{
    [JsonIgnore]
    public IReadOnlyList<OpenWithFile> All => Files is { Count: > 0 } files ? files : [File];
}

/// <summary>What a handler's dialog closes with (the platform's FileHandlerResult).</summary>
public sealed record OpenWithResult(bool Changed, string? Version = null);
