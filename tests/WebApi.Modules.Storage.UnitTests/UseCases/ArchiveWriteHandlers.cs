using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Modules.Storage.UseCases.Restores;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>
/// <c>storage.archive-write</c>: the central archive's service client makes collections, imports into them, asks for restores of their files and
/// deletes their files without an entry on any access list, and nothing outside a collection; <c>storage.lifecycle</c> does not widen it.
/// </summary>
public class ArchiveWriteHandlers
{
    private static readonly string Hash = new('A', 64);
    private readonly HandlerFixture _f = new();
    private readonly Item _root;
    private readonly Item _news;
    private readonly Item _newsFile;
    private readonly Item _collection;
    private readonly Item _archived;
    private readonly List<ImportJob> _jobs = [];
    private readonly PlainTickets _seal = new();

    public ArchiveWriteHandlers()
    {
        // Only "bob" has entries; the caller "ana" (the service client) has none at all.
        _root = _f.Put(Root(Allow(PrincipalKind.User, "bob", StorageRights.FullControl)));
        _news = _f.Put(Folder(_root, "News", "bob"));
        _newsFile = _f.Put(File(_news, "photo.png", "bob"));
        _collection = _f.Put(Item.CreateCollection(_root, "daily", "bob", Now));
        _archived = _f.Put(File(_collection, "report.pdf", "bob"));
        _f.Store.TopFolderAsync(FolderRole.Root, Arg.Any<CancellationToken>()).Returns(_root);
        _f.Store.When(s => s.Add(Arg.Any<ImportJob>())).Do(call => _jobs.Add(call.Arg<ImportJob>()));
        _f.Store.ImportOfTicketAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => _jobs.FirstOrDefault(j => j.TicketId == call.Arg<Guid>()));
        _f.Stores.OriginOf(Arg.Any<string>()).Returns(ConnectionOrigin.Host);
    }

    private void Grant(params string[] permissions)
    {
        foreach (var p in permissions) _f.Scopes.HasPermissionAsync(p, Arg.Any<CancellationToken>()).Returns(true);
    }

    private Task<Result<ItemDto>> CreateAsync(Guid? parent, string name) =>
        new CreateCollectionHandler(_f.Store, _f.Caller, _f.Stores).Handle(new CreateCollectionCommand(parent, name, null), Ct).AsTask();

    private Task<Result<ImportDto>> ImportAsync(Guid folder)
    {
        var data = new ExportTicketData(Guid.NewGuid(), "daily", null, Guid.NewGuid(), 1, "t/daily/2026/12/k", "host|b|", true, "report.pdf", "application/pdf", 1234, Hash, null,
            Now, Now + TimeSpan.FromMinutes(10), "ana");
        var handler = new StartImportHandler(_f.Store, _f.Access, _f.Caller, _f.Stores, _seal, Substitute.For<ITicketFetcher>(), _f.Tenant,
            Options.Create(new StorageOptions { Default = new BlobPlacement { Connection = "host", Bucket = "b", Prefix = "acme/" } }), Substitute.For<IStorageWork>());
        return handler.Handle(new StartImportCommand(_seal.Protect(data), folder, null, NameConflict.KeepBoth), Ct).AsTask();
    }

    private Task<Result<BatchResult>> DeleteAsync(Guid id, bool permanent = false) =>
        new DeleteItemsHandler(_f.Store, _f.Access, _f.Caller, _f.Purger).Handle(new DeleteItemsCommand([id], permanent), Ct).AsTask();

    private Task<Result<RestoreDto>> RestoreAsync(Guid id) =>
        new RequestRestoreHandler(_f.Access, _f.Store, _f.Stores, _f.Caller, Options.Create(new StorageOptions()), null!, null!, Substitute.For<IStorageWork>(), _f.Tenant)
            .Handle(new RequestRestoreCommand(id, null, null, null, null), Ct).AsTask();

    [Fact]
    public async Task WithoutTheRightNothingIsAllowed()
    {
        (await CreateAsync(null, "x")).Status.ShouldBe(ResultStatus.Forbidden);
        (await ImportAsync(_collection.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        (await DeleteAsync(_archived.Id)).Value.Failed.Count.ShouldBe(1);
        _archived.IsDeleted.ShouldBeFalse();
        (await RestoreAsync(_archived.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        (await new FindCollectionHandler(_f.Store, _f.Caller).Handle(new FindCollectionQuery("daily"), Ct)).Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task LifecycleAndArchiveReadAloneAddNothingToTheIntake()
    {
        Grant(StoragePermissions.Lifecycle, StoragePermissions.ArchiveRead, StoragePermissions.LegalHolds);

        (await ImportAsync(_collection.Id)).Status.ShouldBe(ResultStatus.Forbidden); // lifecycle services no longer skip the list for imports
        (await DeleteAsync(_archived.Id)).Value.Failed.Count.ShouldBe(1);
        (await RestoreAsync(_archived.Id)).Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task ArchiveWriteMakesCollectionsAtTheTopOrInsideACollectionOnly()
    {
        Grant(StoragePermissions.ArchiveWrite);

        var top = await CreateAsync(null, "weekly");
        top.IsSuccess.ShouldBeTrue(string.Join(";", top.Errors));
        top.Value.Role.ShouldBe(FolderRole.Collection);
        (await CreateAsync(_collection.Id, "sub")).IsSuccess.ShouldBeTrue();
        (await CreateAsync(_news.Id, "sneaky")).Status.ShouldBe(ResultStatus.Forbidden); // not inside the News folder
        (await CreateAsync(_collection.Id, "sub")).Status.ShouldBe(ResultStatus.Conflict);
    }

    [Fact]
    public async Task ArchiveWriteFindsACollectionByNameAndNothingElse()
    {
        Grant(StoragePermissions.ArchiveWrite);
        var find = new FindCollectionHandler(_f.Store, _f.Caller);

        (await find.Handle(new FindCollectionQuery("daily"), Ct)).Value.Id.ShouldBe(_collection.Id);
        (await find.Handle(new FindCollectionQuery("DAILY"), Ct)).Value.Id.ShouldBe(_collection.Id);
        (await find.Handle(new FindCollectionQuery("News"), Ct)).Status.ShouldBe(ResultStatus.NotFound); // a normal folder is not a collection
        (await find.Handle(new FindCollectionQuery("nope"), Ct)).Status.ShouldBe(ResultStatus.NotFound);
    }

    [Fact]
    public async Task ArchiveWriteImportsIntoACollectionButNotIntoAnotherFolder()
    {
        Grant(StoragePermissions.ArchiveWrite, StoragePermissions.Lifecycle);

        var into = await ImportAsync(_collection.Id);
        into.IsSuccess.ShouldBeTrue(string.Join(";", into.Errors));
        _jobs.Count.ShouldBe(1);
        (await ImportAsync(_news.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        (await ImportAsync(_root.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        _jobs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ArchiveWriteDeletesAFileOfACollectionAndNothingElse()
    {
        Grant(StoragePermissions.ArchiveWrite);

        (await DeleteAsync(_newsFile.Id)).Value.Failed.Count.ShouldBe(1); // outside the collections
        _newsFile.IsDeleted.ShouldBeFalse();
        (await DeleteAsync(_collection.Id)).Value.Failed.Count.ShouldBe(1); // not the collection itself
        _collection.IsDeleted.ShouldBeFalse();
        (await DeleteAsync(_news.Id)).Value.Failed.Count.ShouldBe(1);

        var done = await DeleteAsync(_archived.Id);
        done.Value.Failed.ShouldBeEmpty();
        done.Value.Done.Single().Id.ShouldBe(_archived.Id);
        _archived.IsDeleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ArchiveWriteAsksForARestoreOnlyOfAFileOfACollection()
    {
        Grant(StoragePermissions.ArchiveWrite);

        (await RestoreAsync(_newsFile.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        // Past the access check (here it stops at the blob, which this fixture does not store).
        (await RestoreAsync(_archived.Id)).Status.ShouldNotBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task ArchiveWriteCannotReadListShareOrRename()
    {
        Grant(StoragePermissions.ArchiveWrite);

        (await new GetItemHandler(_f.Store, _f.Access, _f.Caller).Handle(new GetItemQuery(_archived.Id), Ct)).Status.ShouldBe(ResultStatus.Forbidden);
        (await new ListFolderHandler(_f.Store, _f.Access, _f.Thumbnails).Handle(new ListFolderQuery(_collection.Id), Ct)).Status.ShouldBe(ResultStatus.Forbidden);
        (await new CreateFolderHandler(_f.Store, _f.Access, _f.Caller).Handle(new CreateFolderCommand(_collection.Id, "x", false), Ct)).IsSuccess.ShouldBeFalse();
        (await new RenameItemHandler(_f.Store, _f.Access, _f.Caller).Handle(new RenameItemCommand(_archived.Id, "y.pdf", null), Ct)).IsSuccess.ShouldBeFalse();
    }
}
