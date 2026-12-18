using System.Reflection;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.ModularBlazor.Abstractions.Files;
using soft.square.net.Share.All;

namespace soft.square.net.Module.Storage.OpenWith;

/// <summary>
/// The File Browser's "open with" list: the platform's file handlers (or Storage's own, on a host without the registry),
/// plus the Explorer extensions of the older kind (dialogs that provide <c>storage:file-action</c>), adapted into handlers.
/// It decides which handler the explorer offers for a file: the handler takes the file's type, the file's access list
/// allows the verb (<see cref="StorageAccess"/>), and Storage's own conditions hold (the office editor's extensions).
/// No I/O: the page gives it what it read.
/// </summary>
public sealed class OpenWithCatalog
{
    /// <summary>Menu ids of handler commands start with this; the rest is the handler id.</summary>
    public const string MenuPrefix = "open-with:";

    private readonly Dictionary<string, OpenWithHandler> _byMenuId;

    /// <param name="handlers">The registry's handlers (permission-filtered), or null when the host has none.</param>
    /// <param name="legacyFileActions">Dialogs that provide <c>storage:file-action</c> (the older Explorer extension).</param>
    /// <param name="officeExtensions">".docx" and so on, the extensions the office editor opens now (empty: it is off).</param>
    public OpenWithCatalog(IReadOnlyList<OpenWithHandler>? handlers, IReadOnlyList<ModuleDialogInfo> legacyFileActions,
        IReadOnlySet<string> officeExtensions)
    {
        var list = (handlers ?? OwnHandlers()).ToList();
        // An older extension whose dialog is also a handler's is the same thing: the handler is kept.
        var dialogs = new HashSet<string>(list.Select(h => h.Dialog), StringComparer.OrdinalIgnoreCase);
        list.AddRange(legacyFileActions.Where(d => !dialogs.Contains(d.Id)).Select(Adapt));
        Handlers = list
            .OrderBy(h => OpenWithVerbs.Rank(h.Verb))
            .ThenByDescending(h => h.Priority)
            .ThenBy(h => h.ModuleId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        OfficeExtensions = officeExtensions;
        _byMenuId = Handlers.ToDictionary(MenuId, StringComparer.Ordinal);
    }

    /// <summary>Every handler, grouped by verb (View, Edit, Describe), best first in each.</summary>
    public IReadOnlyList<OpenWithHandler> Handlers { get; }

    public IReadOnlySet<string> OfficeExtensions { get; }

    public static string MenuId(OpenWithHandler handler) => MenuPrefix + handler.Id;

    public OpenWithHandler? ByMenuId(string menuId) => _byMenuId.GetValueOrDefault(menuId);

    public IEnumerable<string> MenuIds => _byMenuId.Keys;

    /// <summary>The handlers offered for one file, in menu order.</summary>
    public IReadOnlyList<OpenWithHandler> For(StorageFile file, string? verb = null) =>
        Handlers.Where(h => (verb is null || string.Equals(h.Verb, verb, StringComparison.OrdinalIgnoreCase)) && Offers(h, file)).ToList();

    /// <summary>The handlers offered for all these files at once: one file, any; several, only those taking several.</summary>
    public IReadOnlyList<OpenWithHandler> For(IReadOnlyList<StorageFile> files, string? verb = null) => files.Count switch
    {
        0 => [],
        1 => For(files[0], verb),
        _ => For(files[0], verb).Where(h => h.Multiple && files.All(f => Offers(h, f))).ToList(),
    };

    /// <summary>The best handler of a verb for the file (View: what Open and a double-click do), or null.</summary>
    public OpenWithHandler? Default(StorageFile file, string verb = OpenWithVerbs.View) =>
        For(file, verb).OrderByDescending(h => h.Priority).FirstOrDefault();

    /// <summary>Whether the explorer offers the handler for this file.</summary>
    public bool Offers(OpenWithHandler handler, StorageFile file)
    {
        // An older extension took any file, a file of unknown type too.
        if (file.IsFolder || !(handler.Legacy || handler.Matches(file.ContentType, file.Name))) return false;
        if (!StorageAccess.Allows(handler, file)) return false;
        if (StorageFileHandlers.Office.Contains(handler.Id)
            && (OpenWithHandler.Extension(file.Name) is not { } ext || !OfficeExtensions.Contains(ext))) return false;
        // Withdraw on a served file, Reinstate on a withdrawn one (the dialog has the history and both actions).
        if (string.Equals(handler.Id, StorageFileHandlers.Id(StorageFileHandlers.Withdraw), StringComparison.OrdinalIgnoreCase)) return file.Withdrawn is null;
        if (string.Equals(handler.Id, StorageFileHandlers.Id(StorageFileHandlers.Reinstate), StringComparison.OrdinalIgnoreCase)) return file.Withdrawn is not null;
        return true;
    }

    /// <summary>
    /// The menu entries the explorer must hide on this file: handlers not offered for it, and those the explorer's own
    /// Open (the default View handler) and Edit (the default Edit handler, images) already open with the same dialog.
    /// </summary>
    public IEnumerable<string> Deny(StorageFile file)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Default(file) is { } open) covered.Add(open.Dialog);
        if (file.IsImage && Default(file, OpenWithVerbs.Edit) is { } edit) covered.Add(edit.Dialog);
        foreach (var h in Handlers)
            if (!Offers(h, file) || covered.Contains(h.Dialog)) yield return MenuId(h);
    }

    /// <summary>
    /// What the banner after an upload offers for the uploaded files: the best Describe handler of another module that
    /// takes them all (one that takes several files, when there are several), else an older <c>storage:after-upload</c>
    /// dialog. Null: no banner. Storage's own are left out: neither the focal point nor the takedown ("Withdraw…", which
    /// takes any file) is something to suggest for a new upload.
    /// </summary>
    public OpenWithHandler? AfterUpload(IReadOnlyList<StorageFile> files, IReadOnlyList<ModuleDialogInfo> legacyAfterUpload)
    {
        if (files.Count == 0) return null;
        if (For(files, OpenWithVerbs.Describe).FirstOrDefault(h => !h.Legacy
                && !string.Equals(h.ModuleId, StorageFileHandlers.ModuleId, StringComparison.OrdinalIgnoreCase)) is { } handler)
            return handler;
        return legacyAfterUpload.Count == 0 ? null : Adapt(legacyAfterUpload[0]);
    }

    /// <summary>An older Explorer extension (<c>storage:file-action</c>) as a handler: Describe, any file, several at once.</summary>
    internal static OpenWithHandler Adapt(ModuleDialogInfo dialog) =>
        new(Id: $"{DialogIds.ModuleOf(dialog.Id) ?? dialog.Id}:{dialog.Id}", Title: dialog.Title ?? dialog.Id, Dialog: dialog.Id,
            Verb: OpenWithVerbs.Describe, MimeTypes: ["*/*"], Icon: "tag", Priority: -100, Multiple: true) { Legacy = true };

    /// <summary>Storage's own handlers, read from its assembly (a host without the platform's registry).</summary>
    internal static IReadOnlyList<OpenWithHandler> OwnHandlers() =>
        typeof(StorageFileHandlers).Assembly.GetCustomAttributes<FileHandlerAttribute>()
            .Select(a => new OpenWithHandler(StorageFileHandlers.Id(a.Id), a.Title, a.Dialog, a.Verb.ToLowerInvariant(),
                a.MimeTypes.Length == 0 ? null : a.MimeTypes, a.Extensions.Length == 0 ? null : a.Extensions,
                a.Permissions.Length == 0 ? null : a.Permissions, a.Icon, a.Priority, null, a.Multiple))
            .ToList();
}

/// <summary>A file of the explorer, as far as "open with" needs it.</summary>
/// <param name="Rights">StorageRights of the server for this item (a number).</param>
/// <param name="Clean">Its bytes may be handed out: virus-checked and not withdrawn.</param>
/// <param name="Withdrawn">The withdrawal's reason class (legal, rights, editorial) when its current version is withdrawn.</param>
public sealed record StorageFile(Guid Id, string Name, string? ContentType, bool IsFolder, int Rights, bool Clean,
    long? Size = null, int? Version = null, Guid? FolderId = null, string? Withdrawn = null)
{
    public bool IsImage => ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    public OpenWithFile ToRef() => new(Id.ToString(), Name, ContentType, Size, Version?.ToString());
}

/// <summary>What the file's access list must allow for a handler (the API checks again when the dialog reads or saves).</summary>
public static class StorageAccess
{
    /// <summary>StorageRights.ReadData (ListFolder on a folder).</summary>
    public const int Read = 0x1;

    /// <summary>StorageRights.WriteData (CreateFiles on a folder).</summary>
    public const int Write = 0x2;

    /// <summary>
    /// Every handler needs the right to read the file; Edit, and Storage's own handlers that change the file or its
    /// renditions, the right to write it as well. View and Edit are not offered on a file that is not virus-checked yet
    /// (or infected): its bytes are not handed out. Describe is (what is known about a file, such as its keywords, can be
    /// written while the scan runs, right after an upload).
    /// </summary>
    public static bool Allows(OpenWithHandler handler, StorageFile file)
    {
        if (!Has(file.Rights, Read)) return false;
        var bytes = !string.Equals(handler.Verb, OpenWithVerbs.Describe, StringComparison.OrdinalIgnoreCase)
                    || StorageFileHandlers.NeedWrite.Contains(handler.Id);
        if (bytes && !file.Clean) return false;
        var write = string.Equals(handler.Verb, OpenWithVerbs.Edit, StringComparison.OrdinalIgnoreCase)
                    || StorageFileHandlers.NeedWrite.Contains(handler.Id);
        return !write || Has(file.Rights, Write);
    }

    private static bool Has(int rights, int right) => (rights & right) == right;
}
