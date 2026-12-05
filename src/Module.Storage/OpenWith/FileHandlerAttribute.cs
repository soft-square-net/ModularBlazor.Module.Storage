// A copy of the platform's [FileHandler] (ModularBlazor.Abstractions.Files, Platform preview.21 and later), for as long
// as this module builds on an older platform package. The server reads the attribute from the module's metadata by its
// full name, so this copy declares the module's file handlers exactly as the platform's own would.
//
// When the module moves to platform packages >= preview.21: delete this file, and "using soft.square.net.Share.All;"
// gives FileVerbs to StorageFileHandlers.cs (the compiler warns CS0436 until then if both are present).

namespace soft.square.net.ModularBlazor.Abstractions.Files;

/// <summary>
/// Declares a file handler: an "Open with" entry for some file types, opened as one of the module's own dialogs.
/// Same shape as the platform's attribute; see StorageFileHandlers.cs.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class FileHandlerAttribute(string id, string title, string dialog) : Attribute
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Dialog { get; } = dialog;
    public string Verb { get; set; } = "view";
    public string[] MimeTypes { get; set; } = [];
    public string[] Extensions { get; set; } = [];
    public string[] Permissions { get; set; } = [];
    public string? Icon { get; set; }
    public int Priority { get; set; }
    public bool Multiple { get; set; }
}
