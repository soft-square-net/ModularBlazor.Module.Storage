using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.ModularBlazor.Abstractions.Lookups;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>Where a picker opened with preferPublic starts.</summary>
public sealed class PublicFoldersTests
{
    private static LookupItem Folder(int id, string name, string path, bool canWrite) => new(Id(id).ToString(), name)
    {
        Extra = new Dictionary<string, string?> { ["path"] = path, ["isPublic"] = "true", ["canWrite"] = canWrite ? "true" : "false" },
    };

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    [Fact]
    public void AFolderTheUserMayAddToComesFirstThenTheOneNearestToTheTop() =>
        PublicFolders.Choose([Folder(1, "A", "Files / A", false), Folder(2, "Old", "Files / B / Old", true), Folder(3, "Pictures", "Files / Pictures", true)])
            .ShouldBe(Id(3));

    [Fact]
    public void WithoutOneToAddToAnyPublicFolderIsOpened() =>
        PublicFolders.Choose([Folder(1, "A", "Files / A", false)]).ShouldBe(Id(1));

    [Fact]
    public void WithoutAPublicFolderThereIsNoStart() => PublicFolders.Choose([]).ShouldBeNull();
}
