using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>
/// <c>storage.archive-read</c>: Archiving's service client reads one file by its id (properties, link, export ticket) without an entry on its
/// access list, and can do nothing else; <c>storage.lifecycle</c> alone does not read properties.
/// </summary>
public class ArchiveReadHandlers
{
    private readonly HandlerFixture _f = new();
    private readonly Item _root;
    private readonly Item _folder;
    private readonly Item _file;

    public ArchiveReadHandlers()
    {
        // Only "bob" has entries; the caller "ana" (the service client) has none at all.
        _root = _f.Put(Root(Allow(PrincipalKind.User, "bob", StorageRights.FullControl)));
        _folder = _f.Put(Folder(_root, "News", "bob"));
        _file = _f.Put(File(_folder, "photo.png", "bob"));
        var blob = Blob.Create(_file.Current!.BlobKey, "", _file.Size, Now);
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([blob]);
        _f.Blobs.GetDownloadUrlAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new Uri("https://minio.test/signed"));
    }

    private void Grant(string permission) => _f.Scopes.HasPermissionAsync(permission, Arg.Any<CancellationToken>()).Returns(true);

    private Task<Result<ItemDetail>> GetAsync(Guid id) => new GetItemHandler(_f.Store, _f.Access, _f.Caller).Handle(new GetItemQuery(id), Ct).AsTask();

    private Task<Result<DownloadLink>> LinkAsync(Guid id) =>
        new GetDownloadLinkHandler(_f.Access, _f.Store, _f.Stores, _f.Tickets, _f.Tenant, _f.Caller, Options.Create(new StorageOptions()))
            .Handle(new GetDownloadLinkQuery(id, null, false), Ct).AsTask();

    private Task<Result<ExportTicketDto>> TicketAsync(Guid id) =>
        new CreateExportTicketHandler(_f.Store, _f.Access, _f.Caller, _f.Stores, Substitute.For<IExportTickets>(), _f.Tenant, Options.Create(new StorageOptions()))
            .Handle(new CreateExportTicketCommand(id, null, "archive", null), Ct).AsTask();

    [Fact]
    public async Task WithoutTheRightAFileWithoutAnEntryIsRefusedEverywhere()
    {
        (await GetAsync(_file.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        (await LinkAsync(_file.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        (await TicketAsync(_file.Id)).Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task LifecycleAloneDoesNotReadTheProperties()
    {
        Grant(StoragePermissions.Lifecycle);

        (await GetAsync(_file.Id)).Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task ArchiveReadReadsOneFilesPropertiesWithoutAnEntry()
    {
        Grant(StoragePermissions.ArchiveRead);

        var detail = await GetAsync(_file.Id);

        detail.IsSuccess.ShouldBeTrue();
        detail.Value.Item.Id.ShouldBe(_file.Id);
        detail.Value.Item.Rights.ShouldBe((int)(StorageRights.ReadAttributes | StorageRights.ListFolder)); // shown with no right to change anything
        detail.Value.Path.Select(p => p.Id).ShouldContain(_folder.Id); // the archive's folder rules need the ancestors
    }

    [Fact]
    public async Task ArchiveReadStillDoesNotSeeWhatIsInTheBinOrMissing()
    {
        Grant(StoragePermissions.ArchiveRead);

        (await GetAsync(Guid.NewGuid())).Status.ShouldBe(ResultStatus.NotFound);
        _file.Delete("bob", Now);
        (await GetAsync(_file.Id)).Status.ShouldBe(ResultStatus.NotFound);
        (await LinkAsync(_file.Id)).Status.ShouldBe(ResultStatus.NotFound);
        (await TicketAsync(_file.Id)).Status.ShouldBe(ResultStatus.NotFound);
    }

    [Fact]
    public async Task ArchiveReadGetsALinkAndPassesTheAccessListForATicket()
    {
        Grant(StoragePermissions.ArchiveRead);

        (await LinkAsync(_file.Id)).Value.Url.ShouldBe(new Uri("https://minio.test/signed"));
        // The ticket handler goes past the access list (not Forbidden); here it stops at the bytes, which this fixture does not store.
        (await TicketAsync(_file.Id)).Status.ShouldNotBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task ArchiveReadStillRefusesAFileThatIsNotClean()
    {
        Grant(StoragePermissions.ArchiveRead);
        var infected = Blob.Create(_file.Current!.BlobKey, "", _file.Size, Now, scan: true);
        infected.Scanned("Eicar", Now);
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([infected]);

        (await LinkAsync(_file.Id)).Status.ShouldBe(ResultStatus.Conflict);
        (await TicketAsync(_file.Id)).Status.ShouldBe(ResultStatus.Conflict);
    }

    [Fact]
    public async Task ArchiveReadCannotListWriteOrDelete()
    {
        Grant(StoragePermissions.ArchiveRead);

        var listed = await new ListFolderHandler(_f.Store, _f.Access, _f.Thumbnails).Handle(new ListFolderQuery(_folder.Id), Ct);
        listed.Status.ShouldBe(ResultStatus.Forbidden);
        var root = await new ListFolderHandler(_f.Store, _f.Access, _f.Thumbnails).Handle(new ListFolderQuery(_root.Id), Ct);
        root.Status.ShouldBe(ResultStatus.Forbidden);

        var created = await new CreateFolderHandler(_f.Store, _f.Access, _f.Caller).Handle(new CreateFolderCommand(_folder.Id, "x", false), Ct);
        created.IsSuccess.ShouldBeFalse();

        var renamed = await new RenameItemHandler(_f.Store, _f.Access, _f.Caller).Handle(new RenameItemCommand(_file.Id, "y.png", null), Ct);
        renamed.IsSuccess.ShouldBeFalse();

        var deleted = await new DeleteItemsHandler(_f.Store, _f.Access, _f.Caller, _f.Purger).Handle(new DeleteItemsCommand([_file.Id]), Ct);
        deleted.Value.Failed.Count.ShouldBe(1);
        _file.IsDeleted.ShouldBeFalse();
    }
}
