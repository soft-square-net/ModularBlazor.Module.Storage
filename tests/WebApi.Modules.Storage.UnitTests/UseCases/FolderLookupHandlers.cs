using System.Globalization;
using soft.square.net.WebApi.Modules.Storage.Core.GroupAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Lookups;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>
/// The <c>storage.folders</c> lookup's source: only folders the caller may list (the access lists evaluated as the
/// explorer does), each under the nearest folder above it they may also list.
/// <code>
/// Files (Everyone: Read)
///   News                      (Editors: Modify)
///     Hidden                  (ana: deny List folder)
///     notes.txt
///   Secret                    (not inheriting; bob only)
///     For ana                 (ana: Read)
///       Inner
/// Users (Everyone: Traverse)
///   ana, bob                  (homes)
/// </code>
/// </summary>
public class FolderLookupHandlers
{
    private readonly StorageGroup _editors = StorageGroup.Create("Editors", null, ["carol"], Now);
    private Item _root = null!, _news = null!, _hidden = null!, _secret = null!, _forAna = null!, _inner = null!;
    private Item _homes = null!, _anaHome = null!, _bobHome = null!;

    private HandlerFixture Seed(HandlerFixture f)
    {
        _root = f.Put(Root(Allow(PrincipalKind.Everyone, null, StorageRights.Read)));
        _news = f.Put(Folder(_root, "News"));
        Set(_news, true, Allow(PrincipalKind.Group, _editors.Id.ToString(), StorageRights.Modify));
        _hidden = f.Put(Folder(_news, "Hidden"));
        Set(_hidden, true, Deny(PrincipalKind.User, "ana", StorageRights.ListFolder));
        f.Put(File(_news, "notes.txt"));
        _secret = f.Put(Folder(_root, "Secret"));
        Set(_secret, false, Allow(PrincipalKind.User, "bob", StorageRights.FullControl));
        _forAna = f.Put(Folder(_secret, "For ana"));
        Set(_forAna, true, Allow(PrincipalKind.User, "ana", StorageRights.Read));
        _inner = f.Put(Folder(_forAna, "Inner"));
        _homes = f.Put(Item.CreateTop("acme", FolderRole.Homes, "Users",
            [AccessEntry.Create(PrincipalKind.Everyone, null, null, AceType.Allow, StorageRights.Traverse | StorageRights.ReadAttributes)], Now));
        _anaHome = f.Put(Item.CreateHome(_homes, "ana", Now));
        _bobHome = f.Put(Item.CreateHome(_homes, "bob", Now));
        return f;
    }

    private static Task<IReadOnlyList<FolderChoice>> List(HandlerFixture f) => new FolderChoices(f.Store, f.Caller).ListAsync(Ct);

    [Fact]
    public async Task OnlyTheFoldersTheCallerMayListAreListed()
    {
        var folders = await List(Seed(new HandlerFixture("ana")));

        // Not Hidden (denied), Secret (bob only), Users (traverse only), bob's home, or the file.
        folders.Select(f => f.Id).ShouldBe([_root.Id, _news.Id, _forAna.Id, _inner.Id, _anaHome.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task AFolderUnderOneTheCallerCannotListMovesUpToTheNearestListableFolder()
    {
        var folders = (await List(Seed(new HandlerFixture("ana")))).ToDictionary(f => f.Id);

        folders[_root.Id].ParentId.ShouldBeNull();
        folders[_news.Id].ParentId.ShouldBe(_root.Id);
        folders[_forAna.Id].ParentId.ShouldBe(_root.Id); // Secret is skipped, its name too
        folders[_forAna.Id].Path.ShouldBe("Files / For ana");
        folders[_inner.Id].ParentId.ShouldBe(_forAna.Id);
        folders[_inner.Id].Path.ShouldBe("Files / For ana / Inner");
        folders[_anaHome.Id].ParentId.ShouldBeNull(); // Users cannot be listed: the home is a top entry
        folders[_anaHome.Id].TopId.ShouldBe(_homes.Id);
    }

    [Fact]
    public async Task AGroupEntryOpensAFolderToItsMembers()
    {
        var f = Seed(new HandlerFixture("carol"));
        Set(_secret, false, Allow(PrincipalKind.Group, _editors.Id.ToString(), StorageRights.Read));
        f.Groups.ListAsync(Arg.Any<ISpecification<StorageGroup>>(), Arg.Any<CancellationToken>()).Returns([_editors]);

        var folders = (await List(f)).ToDictionary(x => x.Id);

        folders.Keys.ShouldContain(_secret.Id);
        folders.Keys.ShouldContain(_hidden.Id); // the deny names ana only
        folders.Keys.ShouldNotContain(_anaHome.Id);
        folders[_news.Id].CanWrite.ShouldBeTrue(); // Modify through the group
        folders[_root.Id].CanWrite.ShouldBeFalse();
    }

    [Fact]
    public async Task TheGroupsColumnNamesTheGroupsAFolderIsOpenTo()
    {
        var folders = (await List(Seed(new HandlerFixture("ana")))).ToDictionary(f => f.Id);

        var editors = _editors.Id.ToString("D").ToLowerInvariant();
        folders[_news.Id].Groups.ShouldBe(editors);
        folders[_forAna.Id].Groups.ShouldBeEmpty();
        folders[_root.Id].Groups.ShouldBeEmpty();
    }

    [Fact]
    public async Task AStorageAdminSeesEveryFolder()
    {
        var folders = await List(Seed(new HandlerFixture("dana", admin: true)));

        folders.Select(f => f.Id).ShouldBe(
            [_root.Id, _news.Id, _hidden.Id, _secret.Id, _forAna.Id, _inner.Id, _homes.Id, _anaHome.Id, _bobHome.Id], ignoreOrder: true);
        folders.Single(f => f.Id == _forAna.Id).ParentId.ShouldBe(_secret.Id);
        folders.ShouldAllBe(f => f.CanWrite);
    }

    [Fact]
    public async Task SystemFoldersHaveArabicNamesAndTheCallersHomeIsMyFiles()
    {
        var f = Seed(new HandlerFixture("ana"));
        var folders = (await List(f)).ToDictionary(x => x.Id);

        folders[_root.Id].NameAr.ShouldBe("الملفات");
        folders[_anaHome.Id].Name.ShouldBe("My files");
        folders[_anaHome.Id].NameAr.ShouldBe("ملفاتي");
        folders[_news.Id].NameAr.ShouldBe("News"); // folder names are typed once

        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ar");
        try
        {
            (await List(f)).Single(x => x.Id == _inner.Id).Path.ShouldBe("الملفات / For ana / Inner");
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
