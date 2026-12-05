using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.ModularBlazor.Abstractions.Files;

// Storage's own "open with" handlers, in the platform's registry (IFileHandlers) like any other module's. The File
// Browser finds them there; other modules can open a Storage file with them too (Dialogs.ShowAsync with the dialog id and
// { file: { id, name, mimeType }, verb }). Titles are English; i18n/ar.json translates them (key = the title).
// What the file's own access list allows is checked by the File Browser (StorageAccess) and again by the API.

// MudTail's image editor: the edited image becomes the file's new version (or a copy next to it).
[assembly: FileHandler(StorageFileHandlers.EditImage, "Edit image", StorageFileHandlers.ImageEditorDialog,
    Verb = OpenWithVerbs.Edit, MimeTypes = new[] { "image/jpeg", "image/png", "image/webp" },
    Extensions = new[] { ".jpg", ".jpeg", ".png", ".webp" },
    Permissions = new[] { StorageFileHandlers.AccessPermission, StorageFileHandlers.AdminPermission }, Icon = "image", Priority = 100)]

// The point every crop (rendition) of an image keeps in view: what is known about the image, not its pixels.
[assembly: FileHandler(StorageFileHandlers.FocalPoint, "Focal point", StorageFileHandlers.ImageEditorDialog,
    Verb = OpenWithVerbs.Describe, MimeTypes = new[] { "image/jpeg", "image/png", "image/webp" },
    Extensions = new[] { ".jpg", ".jpeg", ".png", ".webp" },
    Permissions = new[] { StorageFileHandlers.AccessPermission, StorageFileHandlers.AdminPermission }, Icon = "crop", Priority = 100)]

// The office editor (Collabora Online over WOPI). The File Browser offers it only for the extensions the editor
// reports (GET /office/capabilities); this list is the widest it may be.
[assembly: FileHandler(StorageFileHandlers.OfficeView, "Open in the office editor", StorageFileHandlers.OfficeDialog,
    Verb = OpenWithVerbs.View, Extensions = new[]
    {
        ".odt", ".ott", ".doc", ".docx", ".docm", ".dot", ".dotx", ".rtf", ".txt",
        ".ods", ".ots", ".xls", ".xlsx", ".xlsm", ".csv",
        ".odp", ".otp", ".ppt", ".pptx", ".pps", ".ppsx", ".odg",
    },
    Permissions = new[] { StorageFileHandlers.AccessPermission, StorageFileHandlers.AdminPermission }, Icon = "file", Priority = 100)]
[assembly: FileHandler(StorageFileHandlers.OfficeEdit, "Edit in the office editor", StorageFileHandlers.OfficeDialog,
    Verb = OpenWithVerbs.Edit, Extensions = new[]
    {
        ".odt", ".ott", ".doc", ".docx", ".docm", ".dot", ".dotx", ".rtf", ".txt",
        ".ods", ".ots", ".xls", ".xlsx", ".xlsm", ".csv",
        ".odp", ".otp", ".ppt", ".pptx", ".pps", ".ppsx", ".odg",
    },
    Permissions = new[] { StorageFileHandlers.AccessPermission, StorageFileHandlers.AdminPermission }, Icon = "edit", Priority = 100)]

namespace soft.square.net.Module.Storage.OpenWith;

/// <summary>Storage's own file handlers and the dialogs they open.</summary>
public static class StorageFileHandlers
{
    public const string ModuleId = "Module.Storage";

    /// <summary>
    /// The image editor: parameters <c>{ file: { id, name, mimeType }, verb }</c>; verb "edit" edits the image, "describe"
    /// opens its focal point. Result <c>{ changed, version }</c> when something was saved.
    /// </summary>
    public const string ImageEditorDialog = "Module.Storage/image-editor";

    /// <summary>
    /// The office editor: parameters <c>{ file: { id, name }, verb }</c>. The API opens the document for editing when
    /// the user may write it, else to read. Result <c>{ changed }</c> after an editing session.
    /// </summary>
    public const string OfficeDialog = "Module.Storage/office";

    public const string EditImage = "edit-image";
    public const string FocalPoint = "focal-point";
    public const string OfficeView = "office-view";
    public const string OfficeEdit = "office-edit";

    /// <summary>StoragePermissions.Access / Admin of the server: the Storage API needs one of them.</summary>
    public const string AccessPermission = "storage.access";
    public const string AdminPermission = "storage.admin";

    /// <summary>"Module.Storage:edit-image".</summary>
    public static string Id(string local) => $"{ModuleId}:{local}";

    /// <summary>Storage's handlers whose dialog changes the file or its renditions: they need the right to write it.</summary>
    internal static readonly IReadOnlySet<string> NeedWrite = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Id(EditImage), Id(FocalPoint), Id(OfficeEdit),
    };

    /// <summary>The office editor's handlers: offered only for the extensions the editor reports.</summary>
    internal static readonly IReadOnlySet<string> Office = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Id(OfficeView), Id(OfficeEdit),
    };
}
