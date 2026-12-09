using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>A download link follows the access lists, except for a caller that manages the lifecycle (as export tickets do).</summary>
public class LinkLifecycleHandlers
{
    private readonly HandlerFixture _f = new();
    private readonly Item _file;

    public LinkLifecycleHandlers()
    {
        // Only "bob" may list; "ana" (the caller) has no entry at all.
        var root = _f.Put(Root(Allow(PrincipalKind.User, "bob", StorageRights.Modify)));
        _file = _f.Put(File(root, "photo.png", "bob"));
        var blob = Blob.Create(_file.Current!.BlobKey, "", _file.Size, Now);
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([blob]);
        _f.Blobs.GetDownloadUrlAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new Uri("https://minio.test/signed"));
    }

    private Task<Result<DownloadLink>> LinkAsync(Guid id, int? version = null) =>
        new GetDownloadLinkHandler(_f.Access, _f.Store, _f.Stores, _f.Tickets, _f.Tenant, _f.Caller, Options.Create(new StorageOptions()))
            .Handle(new GetDownloadLinkQuery(id, version, false), Ct).AsTask();

    [Fact]
    public async Task ACallerWithoutAnEntryIsRefused()
    {
        var link = await LinkAsync(_file.Id);

        link.Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task ALifecycleCallerNeedsNoEntry()
    {
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);

        var link = await LinkAsync(_file.Id);

        link.IsSuccess.ShouldBeTrue();
        link.Value.Url.ShouldBe(new Uri("https://minio.test/signed"));
    }

    [Fact]
    public async Task ALifecycleCallerIsStillRefusedWhatIsInTheBinOrWithoutThatVersion()
    {
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);

        (await LinkAsync(_file.Id, version: 9)).Status.ShouldBe(ResultStatus.NotFound);
        (await LinkAsync(Guid.NewGuid())).Status.ShouldBe(ResultStatus.NotFound);
        _file.Delete("bob", Now);
        (await LinkAsync(_file.Id)).Status.ShouldBe(ResultStatus.NotFound);
    }

    [Fact]
    public async Task ALifecycleCallerIsStillRefusedAFileThatIsNotClean()
    {
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);
        var infected = Blob.Create(_file.Current!.BlobKey, "", _file.Size, Now, scan: true);
        infected.Scanned("Eicar", Now);
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([infected]);

        (await LinkAsync(_file.Id)).Status.ShouldBe(ResultStatus.Conflict);
    }
}
