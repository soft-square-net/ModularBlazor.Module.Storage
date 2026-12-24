using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.ModularBlazor.Abstractions.Lookups;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>Where a picker opened with preferPublic starts. The folders lookup answers one level of the tree at a time.</summary>
public sealed class PublicFoldersTests
{
    private sealed record Folder(int Id, int? Parent, string Name, bool Public, bool CanWrite);

    private sealed class Tree(params Folder[] folders) : ILookupService
    {
        public Task<LookupPage> SearchAsync(string key, LookupQuery query, CancellationToken ct = default)
        {
            key.ShouldBe("storage.folders");
            return Task.FromResult(new LookupPage([.. folders.Where(f => (f.Parent is { } p ? Key(p) : null) == query.Parent).Select(f => new LookupItem(Key(f.Id), f.Name)
            {
                HasChildren = folders.Any(c => c.Parent == f.Id),
                Extra = new Dictionary<string, string?> { ["Path"] = f.Name, ["IsPublic"] = f.Public ? "true" : "false", ["CanWrite"] = f.CanWrite ? "true" : "false" },
            })], false));
        }

        public Task<IReadOnlyList<LookupItem>> ResolveAsync(string key, IReadOnlyCollection<string> keys, IReadOnlyList<LookupFilter>? filters = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<LookupDescriptor>> CatalogAsync(bool refresh = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LookupDescriptor?> FindAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static string Key(int n) => Id(n).ToString();
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    private static Task<Guid?> Start(params Folder[] folders) => PublicFolders.StartAsync(new Tree(folders), TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_public_folder_below_the_top_is_found() =>
        (await Start(new(1, null, "Files", false, false), new(2, null, "My files", false, true), new(3, 1, "News", false, true), new(4, 3, "Pictures", true, true)))
            .ShouldBe(Id(4));

    [Fact]
    public async Task One_the_user_may_add_to_comes_before_one_they_may_only_read() =>
        (await Start(new(1, null, "Files", false, false), new(2, 1, "Archive", true, false), new(3, 1, "Pictures", true, true))).ShouldBe(Id(3));

    [Fact]
    public async Task One_they_may_only_read_is_better_than_none() =>
        (await Start(new(1, null, "Files", false, false), new(2, 1, "Archive", true, false))).ShouldBe(Id(2));

    [Fact]
    public async Task Without_a_public_folder_there_is_no_start() => (await Start(new Folder(2, null, "My files", false, true))).ShouldBeNull();
}
