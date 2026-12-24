using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using soft.square.net.ModularBlazor.Abstractions.Lookups;

namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>
/// Where a dialog opened with <c>preferPublic</c> starts: the public folder the user may add files to (the nearest to the
/// top, then by name), else any public folder they may open. A file for a page readers see is then found, or uploaded, where
/// it can be published; My files, where the dialogs start otherwise, is private.
/// </summary>
public static class PublicFolders
{
    private const string Folders = "storage.folders"; // Storage's own lookup (FolderChoice)
    private const int Most = 100;

    /// <summary>The folder, or null when there is none or the folders cannot be read (the dialog then opens My files).</summary>
    public static async Task<Guid?> StartAsync(ILookupService lookups, CancellationToken ct = default)
    {
        try
        {
            var page = await lookups.SearchAsync(Folders, new LookupQuery { Filters = [new LookupFilter("IsPublic", "eq", "true")], Take = Most }, ct);
            return Choose(page.Items);
        }
        catch (AccessTokenNotAvailableException) { throw; }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    public static Guid? Choose(IEnumerable<LookupItem> folders) =>
        folders.OrderByDescending(CanWrite).ThenBy(f => (Extra(f, "Path") ?? "").Count(c => c == '/')).ThenBy(f => f.Text, StringComparer.CurrentCulture)
            .Select(f => Guid.TryParse(f.Key, out var id) ? id : (Guid?)null).FirstOrDefault(id => id is not null);

    private static bool CanWrite(LookupItem folder) => bool.TryParse(Extra(folder, "CanWrite"), out var can) && can;

    /// <summary>A column by its name in any casing, as the server may send it either way.</summary>
    private static string? Extra(LookupItem folder, string column) =>
        folder.Extra?.FirstOrDefault(e => string.Equals(e.Key, column, StringComparison.OrdinalIgnoreCase)).Value;
}
