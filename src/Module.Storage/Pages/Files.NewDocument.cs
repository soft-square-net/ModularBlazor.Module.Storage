using System.Globalization;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.Documents;
using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>
/// "New" → Word document, Excel workbook, PowerPoint presentation: asks for a name, uploads a blank file into the open
/// folder (an ordinary upload, so the folder's access list, the quotas, versions and the virus check apply), and opens
/// it in the office editor. Offered for the types the editor reports, where the user may add files.
/// </summary>
public partial class Files
{
    /// <summary>The extensions the office editor opens now (empty when it is off).</summary>
    private IReadOnlySet<string> _officeExtensions = new HashSet<string>();

    private sealed class NameQuestion
    {
        public required NewDocumentKind Kind { get; init; }
        public required string Name { get; set; }
        public string? Error { get; set; }
        public TaskCompletionSource<string?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private NameQuestion? _naming;

    private IEnumerable<object> NewDocumentMenuItems() => BlankDocuments.Kinds
        .Where(k => _officeExtensions.Contains(k.Extension))
        .Select(k => (object)new { id = k.MenuId, label = L[k.Title].Value, icon = "file" });

    private async Task<object> NewDocumentAsync(NewDocumentKind kind, Guid folderId)
    {
        if (await AskNameAsync(kind) is not { } name) return false;
        var rightToLeft = CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;
        var item = await SaveFile.UploadAsync(Api, folderId, name, kind.ContentType, BlankDocuments.Create(kind.Extension, rightToLeft),
            replace: false, conflict: NameConflict.KeepBoth);
        // Opened at once when the editor may have it (a virus check, if the server has one, comes first).
        var file = new StorageFile(item.Id, item.Name, item.ContentType, false, StorageAccess.Read | StorageAccess.Write,
            item.Scan == ScanStatus.Clean, item.Size, item.CurrentVersion, folderId);
        if (_openWith.Default(file, OpenWithVerbs.Edit) is { } handler) await OpenHandlerAsync(handler, [file], folderId);
        return new { refresh = true, select = new[] { item.Id.ToString() } };
    }

    /// <summary>The new document's name with its extension; null when the user cancels.</summary>
    private Task<string?> AskNameAsync(NewDocumentKind kind)
    {
        _naming?.Answer.TrySetResult(null);
        _naming = new NameQuestion { Kind = kind, Name = L[kind.DefaultName].Value };
        StateHasChanged();
        return _naming.Answer.Task;
    }

    private void CreateNamed()
    {
        if (_naming is not { } question) return;
        var name = WithExtension(SaveFile.Clean(question.Name), question.Kind.Extension);
        question.Error = SaveFile.Check(SaveFile.Clean(question.Name)) switch
        {
            SaveFile.NameProblem.Empty => L["Type a name."].Value,
            { } => L["This name cannot be used."].Value,
            null => null,
        };
        if (question.Error is not null) return;
        _naming = null;
        question.Answer.TrySetResult(name);
    }

    private void CancelNaming()
    {
        var question = _naming;
        _naming = null;
        question?.Answer.TrySetResult(null);
    }

    /// <summary>"Report" → "Report.docx"; a name that already ends with the extension stays.</summary>
    internal static string WithExtension(string name, string extension) =>
        name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : name + extension;
}
