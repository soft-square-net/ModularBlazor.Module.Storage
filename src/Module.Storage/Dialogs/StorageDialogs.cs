namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>
/// The dialogs this module provides to every module (IModuleDialogs), and what they answer. Other modules do not
/// reference this assembly: the id and the JSON shapes are the contract. Callers keep the ids they get (and, if they
/// like, the names as a snapshot): a file keeps its id through renames, moves and new versions.
/// </summary>
public static class StorageDialogs
{
    /// <summary>
    /// Choose files, in the whole Explorer (the Files page inside the dialog, with all it offers). Parameters <c>{ multiple?: bool, accept?: ["image/*", "application/pdf", ".docx"], folderId?: id,
    /// publicOnly?: bool, preferPublic?: bool }</c>: <c>accept</c> limits the files that can be chosen (content types, "type/*" or
    /// extensions); <c>folderId</c> opens that folder first (else My files); <c>publicOnly</c> offers only files in
    /// public folders (for published pages: they have a stable public address); <c>preferPublic</c> opens a public folder
    /// first (<see cref="PublicFolders"/>) when no <c>folderId</c> is given, and says so when a private file is chosen.
    /// Result <c>{ ids: [...], files: [{ id, name, size, contentType, version, folderId, publicUrl }] }</c>, ids as
    /// strings, in the order chosen; <c>publicUrl</c> is the file's public address when it is in a public folder, else null.
    /// Files that are not virus-checked yet (or infected) cannot be chosen.
    /// It provides <c>picker:asset</c>: <c>accept</c> may also be one comma-separated string (the platform's
    /// PickerParameters), and the result also has the platform's <c>items: [{ id, text, thumbnailUrl, url }]</c>.
    /// </summary>
    public const string PickFiles = "Module.Storage/pick-files";

    /// <summary>
    /// Choose a folder. Parameters <c>{ folderId?: id, rights?: "create" | "read" }</c>: <c>rights</c> is what the user
    /// must be allowed in it ("create": add files, the default; "read": list it). Result <c>{ id, name, path: [{ id,
    /// name }], publicFolder: bool }</c>, path from the top folder down to the chosen folder.
    /// </summary>
    public const string PickFolder = "Module.Storage/pick-folder";

    /// <summary>
    /// Save a file into a folder the user chooses: the save-to-folder dialog of every module that writes a file for the
    /// user (an export), so no module saves to the device. Parameters <c>{ name: "Front page.template.json", text?:
    /// "…", base64?: "…", contentType?: "application/json", folderId?: id, preferPublic?: bool }</c>: the content is <c>text</c> (saved as
    /// UTF-8) or <c>base64</c>; <c>name</c> is the suggested name, which the user may change; <c>folderId</c> opens that
    /// folder first (else, with <c>preferPublic</c>, a public one, else My files). Only folders the user may add files to can be saved into. A name that is taken asks
    /// before it saves, and then the file becomes a new version of the one there (the user needs the right to change
    /// it). Result <c>{ id, name, size, contentType, version, folderId, replaced }</c>, ids as strings; null when cancelled.
    /// </summary>
    public const string SaveFile = "Module.Storage/save-file";
}

/// <summary>
/// How other modules add to the Files explorer without Storage knowing them (Module.Media's "Describe…", keywords and
/// descriptions). Each extension is found in the user's catalog by convention, so a module that is not installed, or
/// that the user may not use, adds nothing.
/// <para>
/// File commands now come from the platform's "open with" registry (IFileHandlers): declare
/// <c>[assembly: FileHandler(id, title, dialog, Verb = ..., MimeTypes = ..., Multiple = ...)]</c> on one of your dialogs
/// instead of <see cref="FileAction"/> and <see cref="AfterUpload"/> (see the README, "Open with"). Both still work, adapted
/// into handlers: a <see cref="FileAction"/> dialog is a Describe handler for any file, taking several; an
/// <see cref="AfterUpload"/> dialog is offered after an upload when no Describe handler takes the uploaded files. A dialog
/// that is both a handler and one of these is shown once, as the handler. <see cref="DetailsLookup"/> and
/// <see cref="Search"/> are not file commands and stay as they are.
/// </para>
/// <list type="bullet">
/// <item><see cref="FileAction"/>: a dialog that provides this capability (<c>Provides = new[] { "storage:file-action" }</c>)
/// becomes a command of the explorer's menu for files (not folders, not the recycle bin), titled by its
/// <c>Title</c>. It is opened with <c>{ ids: [file ids as strings], folderId }</c>, the selected files. Closing it
/// with a result refreshes the folder; cancelling changes nothing. The dialog checks what the user may do itself
/// (its module's API decides); the explorer offers it on every file the user can read.</item>
/// <item><see cref="AfterUpload"/>: after an upload into the open folder, a dialog that provides this capability is
/// offered (never opened by itself) in a banner above the explorer: "Describe 3 files". It is opened like a
/// <see cref="FileAction"/>, with the uploaded files.</item>
/// <item><see cref="DetailsLookup"/>: a lookup named <c>file-details</c> (<c>/api/{module}/lookups/file-details</c>,
/// key = the Storage file id) adds rows to the details pane: the explorer resolves the listed files' ids, and each
/// item's <c>extra["rows"]</c> is a JSON array <c>[{ "label": "…", "value": "…" }]</c> in the request's language.
/// Rows with an empty value are not shown.</item>
/// <item><see cref="Search"/>: a dialog that provides this capability (Module.Media's search by keywords and
/// descriptions) becomes a button above the explorer, titled by its <c>Title</c>. It is opened with
/// <c>{ folderId }</c>, the open folder (null in the recycle bin and "Shared with me"). Closing it with
/// <c>{ fileId, folderId }</c> opens that folder in the explorer and selects the file.</item>
/// </list>
/// </summary>
public static class StorageExtensions
{
    [Obsolete("Declare a file handler instead: [assembly: FileHandler(id, title, dialog, Verb = \"describe\", MimeTypes = new[] { \"*/*\" }, Multiple = true)] (the platform's \"open with\" registry). Still adapted by the File Browser.")]
    public const string FileAction = "storage:file-action";

    [Obsolete("Declare a Describe file handler that takes several files (Multiple = true): the File Browser offers the best one after an upload. Still adapted by the File Browser.")]
    public const string AfterUpload = "storage:after-upload";

    public const string DetailsLookup = "file-details";
    public const string Search = "storage:search";

    /// <summary>
    /// A place in the explorer's places list, contributed by a module (Archiving's "Central archive"). A module declares a
    /// dialog with <c>Provides = new[] { "storage:place" }</c> (only its metadata is read: the dialog is never opened) and
    /// answers the explorer's questions over HTTP under <c>/api/{module}/explorer/</c>, where {module} is the module id
    /// without "Module." in lower case. See the README, "Places from other modules".
    /// </summary>
    public const string Place = "storage:place";
}
