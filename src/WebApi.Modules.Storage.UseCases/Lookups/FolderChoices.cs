using System.Globalization;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Lookups;

/// <summary>
/// One row of the <c>storage.folders</c> lookup: a folder the caller may list, placed under the nearest folder above it
/// that the caller may also list (so the tree never shows a folder the caller cannot open, and a folder shared with
/// them deep in someone else's tree appears at the top, as "Shared with me" does).
/// </summary>
public sealed class FolderChoice
{
    public Guid Id { get; set; }

    /// <summary>The nearest folder above that the caller may list; null at the top of the caller's tree.</summary>
    public Guid? ParentId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>The Arabic name: the system folders' Arabic names, otherwise the folder's own name (names are typed once).</summary>
    public string NameAr { get; set; } = "";

    /// <summary>The names from the top of the caller's tree down to this folder, in the request's language ("Files / News / 2026").</summary>
    public string Path { get; set; } = "";

    /// <summary>The top folder of the tree the folder lives in (the tenant's "Files", or "Users" for home folders).</summary>
    public Guid TopId { get; set; }

    /// <summary>The Storage groups an allow entry of the folder (its own or inherited) opens it to, as comma-separated ids.</summary>
    public string Groups { get; set; } = "";

    /// <summary>Whether anyone may read the files below it without signing in.</summary>
    public bool IsPublic { get; set; }

    /// <summary>Whether the caller may add files to it (Create files / write data).</summary>
    public bool CanWrite { get; set; }
}

/// <summary>
/// The folders of the tenant the caller may list (List folder), with the access lists evaluated as the explorer does
/// (NTFS-style, <see cref="AccessEvaluator"/>); Storage admins see every folder. Files are never listed: picking a
/// file stays with Storage's own file picker.
/// </summary>
public sealed class FolderChoices(IStorageStore store, StorageCaller caller)
{
    public async Task<IReadOnlyList<FolderChoice>> ListAsync(CancellationToken ct)
    {
        var folders = (await store.LiveFoldersAsync(ct)).Where(f => f.IsFolder && !f.IsDeleted).ToArray();
        if (folders.Length == 0) return [];
        var byId = folders.ToDictionary(f => f.Id);
        var admin = await caller.IsAdminAsync(ct);
        var matcher = admin ? null : await caller.MatcherAsync(ct);
        if (matcher is not null) await matcher.PrepareAsync(folders, ct);
        var me = caller.UserId;

        var chains = new Dictionary<Guid, IReadOnlyList<Item>>();
        var rights = new Dictionary<Guid, StorageRights>();
        foreach (var folder in folders)
        {
            var chain = ChainOf(folder, byId);
            if (chain is null) continue; // a broken tree: unreachable, as in the explorer
            chains[folder.Id] = chain;
            rights[folder.Id] = admin ? StorageRights.FullControl : AccessEvaluator.Evaluate(chain, matcher!);
        }

        bool Lists(Guid id) => rights.TryGetValue(id, out var r) && r.HasFlag(StorageRights.ListFolder);
        var arabic = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar";
        var result = new List<FolderChoice>();
        foreach (var (id, chain) in chains)
        {
            if (!Lists(id)) continue;
            var folder = chain[^1];
            var visible = chain.Where(i => Lists(i.Id)).ToArray(); // the folder itself is last
            result.Add(new FolderChoice
            {
                Id = id,
                ParentId = visible.Length > 1 ? visible[^2].Id : null,
                Name = EnglishName(folder, me),
                NameAr = ArabicName(folder, me),
                Path = string.Join(" / ", visible.Select(i => arabic ? ArabicName(i, me) : EnglishName(i, me))),
                TopId = chain[0].Id,
                Groups = string.Join(",", AccessEvaluator.Entries(chain)
                    .Where(e => e.Entry.PrincipalKind == PrincipalKind.Group && e.Entry.Type == AceType.Allow
                        && e.Entry.Rights.HasFlag(StorageRights.ListFolder) && e.Entry.PrincipalId is not null)
                    .Select(e => e.Entry.PrincipalId!.ToLowerInvariant()).Distinct()),
                IsPublic = chain.Any(i => i.IsPublic),
                CanWrite = rights[id].HasFlag(StorageRights.CreateFiles)
            });
        }
        return result;
    }

    private static IReadOnlyList<Item>? ChainOf(Item folder, IReadOnlyDictionary<Guid, Item> byId)
    {
        var chain = new List<Item>(folder.Depth + 1);
        foreach (var id in folder.AncestorIds())
        {
            if (!byId.TryGetValue(id, out var ancestor)) return null;
            chain.Add(ancestor);
        }
        chain.Add(folder);
        return chain;
    }

    private static string EnglishName(Item folder, string me) => folder.Role switch
    {
        FolderRole.Home when string.Equals(folder.OwnerId, me, StringComparison.Ordinal) => "My files",
        _ => folder.Name
    };

    private static string ArabicName(Item folder, string me) => folder.Role switch
    {
        FolderRole.Root => "الملفات",
        FolderRole.Homes => "المستخدمون",
        FolderRole.Home when string.Equals(folder.OwnerId, me, StringComparison.Ordinal) => "ملفاتي",
        _ => folder.Name
    };
}
