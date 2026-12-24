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
    // The lookup is a tree that answers one level at a time: how far down, and how many folders of a level, are looked into.
    private const int Levels = 4, PerLevel = 20, Take = 100;

    /// <summary>The folder, or null when there is none or the folders cannot be read (the dialog then opens My files).</summary>
    public static async Task<Guid?> StartAsync(ILookupService lookups, CancellationToken ct = default)
    {
        Guid? readable = null;
        try
        {
            IReadOnlyList<string?> parents = [null];
            for (var level = 0; level < Levels && parents.Count > 0; level++)
            {
                var pages = await Task.WhenAll(parents.Select(p => lookups.SearchAsync(Folders, new LookupQuery { Parent = p, Take = Take }, ct)));
                var folders = pages.SelectMany(p => p.Items).OrderBy(f => f.Text, StringComparer.CurrentCulture).ToList();
                var open = folders.Where(f => Is(f, "IsPublic")).ToList();
                if (open.FirstOrDefault(f => Is(f, "CanWrite")) is { } best) return Id(best);
                readable ??= open.Select(Id).FirstOrDefault(id => id is not null);
                parents = [.. folders.Where(f => f.HasChildren != false).Take(PerLevel).Select(f => f.Key)];
            }
        }
        catch (AccessTokenNotAvailableException) { throw; }
        catch (Exception e) when (e is not OperationCanceledException) { }
        return readable;
    }

    private static Guid? Id(LookupItem folder) => Guid.TryParse(folder.Key, out var id) ? id : null;

    /// <summary>A yes/no column by its name in any casing, as the server may send it either way.</summary>
    private static bool Is(LookupItem folder, string column) =>
        bool.TryParse(folder.Extra?.FirstOrDefault(e => string.Equals(e.Key, column, StringComparison.OrdinalIgnoreCase)).Value, out var yes) && yes;
}
