using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Holds;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Restores;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>The Deep tier: the rules for moving in and out, the restore read guard, and the processor's restore step (A10).</summary>
public class DeepTierHandlers
{
    private readonly HandlerFixture _f = new();
    private readonly Item _root;
    private readonly Dictionary<string, Blob> _blobs = [];
    private readonly List<RestoreRequest> _restores = [];
    private readonly IBlobStore _deep = Substitute.For<IBlobStore>();

    public DeepTierHandlers()
    {
        _root = _f.Put(Root(Allow(PrincipalKind.Everyone, null, StorageRights.Modify)));
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(call =>
            call.Arg<IReadOnlyCollection<string>>().Where(_blobs.ContainsKey).Select(k => _blobs[k]).ToArray());
        _f.Store.ItemsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
            _f.Items.Where(i => call.Arg<IReadOnlyCollection<Guid>>().Contains(i.Id)).ToArray());
        _f.Store.HasReadableRestoreAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(call =>
            _restores.Any(r => r.BlobKey == call.ArgAt<string>(0) && r.IsReadable(call.ArgAt<DateTimeOffset>(1))));
        _f.Store.RestoresDueAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ => _restores.Where(r => r.IsActive).ToArray());
        _f.Stores.StorageClassOf(Arg.Any<string>()).Returns(call => call.Arg<string>() == "glacier" ? "GLACIER" : "");
        _f.Stores.Get(Arg.Is<string>(s => s.StartsWith("glacier"))).Returns(_deep);
    }

    private (Item File, Blob Blob) FileWithBlob(string name = "scan.pdf", bool clean = true)
    {
        var file = _f.Put(File(_root, name, "ana"));
        var blob = Blob.Create(file.Current!.BlobKey, "", file.Size, Now, scan: !clean);
        
        _blobs[blob.Id] = blob;
        return (file, blob);
    }

    private SetTierHandler Handler(StorageOptions options) =>
        new(_f.Store, _f.Caller, _f.Tenant, Options.Create(options), Substitute.For<IStorageWork>(), _f.Stores);

    private static StorageOptions Configured()
    {
        _ = Now;
        var o = new StorageOptions();
        o.Default.Deep = new TierPlacement { Connection = "glacier", Bucket = "deep" };
        o.Default.Cool = new TierPlacement { Connection = "glacier", Bucket = "cool" };
        return o;
    }

    [Fact]
    public async Task AScannedFileMayGoToDeepOnAGlacierConnection()
    {
        var (file, blob) = FileWithBlob();
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);

        var result = await Handler(Configured()).Handle(new SetTierCommand([file.Id], StorageTier.Deep), Ct);

        result.Value.Done.Count.ShouldBe(1);
        blob.TargetTier.ShouldBe(StorageTier.Deep);
    }

    [Fact]
    public async Task AFileNotScannedYetIsKeptOutOfDeep()
    {
        var (file, blob) = FileWithBlob(clean: false);
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);

        var result = await Handler(Configured()).Handle(new SetTierCommand([file.Id], StorageTier.Deep), Ct);

        result.Value.Done.ShouldBeEmpty();
        blob.TargetTier.ShouldBeNull();
    }

    [Fact]
    public async Task AGlacierConnectionServesNoOtherTier()
    {
        var (file, blob) = FileWithBlob();
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);

        var result = await Handler(Configured()).Handle(new SetTierCommand([file.Id], StorageTier.Cool), Ct);

        result.Value.Done.ShouldBeEmpty();
        blob.TargetTier.ShouldBeNull();
    }

    [Fact]
    public async Task ADeepFileLeavesDeepOnlyWhileARestoredCopyCanBeRead()
    {
        var (file, blob) = FileWithBlob();
        blob.MovedTo("glacier|deep|", StorageTier.Deep, Now, restoreRequired: true);
        var options = new StorageOptions();
        options.Default.Cool = new TierPlacement { Connection = "cool", Bucket = "ia" };
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);

        (await Handler(options).Handle(new SetTierCommand([file.Id], StorageTier.Cool), Ct)).Value.Done.ShouldBeEmpty();

        var restore = RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Standard, 3, "AwsS3", null, null, "ana", null, Now);
        restore.BecameReady(Now, Now.AddDays(3));
        _restores.Add(restore);

        (await Handler(options).Handle(new SetTierCommand([file.Id], StorageTier.Cool), Ct)).Value.Done.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheRunnerAsksTheProviderOnceWithTheMostDaysAndTheFastestSpeed()
    {
        var (file, blob) = FileWithBlob();
        blob.AddReference();
        blob.MovedTo("glacier|deep|", StorageTier.Deep, Now, restoreRequired: true);
        _restores.Add(RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Bulk, 3, "AwsS3", null, null, "ana", null, Now));
        _restores.Add(RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Expedited, 10, "AwsS3", null, null, "bob", null, Now));
        _deep.GetRestoreAsync(blob.Id, Arg.Any<CancellationToken>()).Returns(new ObjectRestore(ObjectRestoreState.Archived, null), new ObjectRestore(ObjectRestoreState.InProgress, null));

        await Runner().RunAsync(Ct);

        await _deep.Received(1).RequestRestoreAsync(blob.Id, 10, RestoreSpeed.Expedited, Arg.Any<CancellationToken>());
        _restores.ShouldAllBe(r => r.Status == RestoreStatus.InProgress);
    }

    [Fact]
    public async Task WhenTheCopyIsThereTheRequestsAreReadyAndTheRequesterIsToldOnce()
    {
        var (file, blob) = FileWithBlob();
        blob.AddReference();
        blob.MovedTo("glacier|deep|", StorageTier.Deep, Now, restoreRequired: true);
        _f.Store.FilesWithBlobAsync(blob.Id, Arg.Any<CancellationToken>()).Returns([file]);
        var request = RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Standard, 7, "AwsS3", null, null, "ana", null, Now);
        _restores.Add(request);
        var until = Now.AddDays(7);
        _deep.GetRestoreAsync(blob.Id, Arg.Any<CancellationToken>()).Returns(new ObjectRestore(ObjectRestoreState.Restored, until));

        await Runner().RunAsync(Ct);
        await Runner().RunAsync(Ct);

        request.Status.ShouldBe(RestoreStatus.Ready);
        request.AvailableUntil.ShouldBe(until);
        request.NotifiedAt.ShouldNotBeNull();
        ((IHasDomainEvents)file).TakeDomainEvents().OfType<ItemEvent>().Count(e => e.Type == StorageEventTypes.RestoreReady).ShouldBe(1);
        await _deep.DidNotReceive().RequestRestoreAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<RestoreSpeed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ABlobThatIsReadableAtOnceMakesTheRequestReadyWithoutAskingTheProvider()
    {
        var (file, blob) = FileWithBlob();
        blob.MovedTo("glacier|deep|", StorageTier.Deep, Now);
        var request = RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Standard, 4, "MinIO", null, null, "ana", null, Now);
        _restores.Add(request);
        _f.Store.FilesWithBlobAsync(blob.Id, Arg.Any<CancellationToken>()).Returns([file]);
        _deep.GetRestoreAsync(blob.Id, Arg.Any<CancellationToken>()).Returns(new ObjectRestore(ObjectRestoreState.NotArchived, null));

        await Runner().RunAsync(Ct);

        request.IsReadable(Now).ShouldBeTrue();
        request.AvailableUntil.ShouldBe(Now.AddDays(4));
        await _deep.DidNotReceive().RequestRestoreAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<RestoreSpeed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AProviderThatCannotBeReachedIsTriedAgainAndGivenUpOnAfterTwoDays()
    {
        var (file, blob) = FileWithBlob();
        blob.AddReference();
        blob.MovedTo("glacier|deep|", StorageTier.Deep, Now, restoreRequired: true);
        var request = RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Standard, 4, "AwsS3", null, null, "ana", null, Now.AddDays(-3));
        var fresh = RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Standard, 4, "AwsS3", null, null, "bob", null, Now);
        _restores.AddRange([request, fresh]);
        _deep.GetRestoreAsync(blob.Id, Arg.Any<CancellationToken>()).Returns<ObjectRestore>(_ => throw new IOException("down"));

        await Runner().RunAsync(Ct);

        request.Status.ShouldBe(RestoreStatus.Failed);
        fresh.Status.ShouldBe(RestoreStatus.Requested);
    }

    [Fact]
    public async Task ABlobWithNoReferencesFailsItsRequests()
    {
        var (file, blob) = FileWithBlob();
        blob.Release();
        var request = RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Standard, 4, "AwsS3", null, null, "ana", null, Now);
        _restores.Add(request);

        await Runner().RunAsync(Ct);

        request.Status.ShouldBe(RestoreStatus.Failed);
    }

    [Fact]
    public async Task ARestoredCopyThatHasExpiredEnds()
    {
        var (file, blob) = FileWithBlob();
        var request = RestoreRequest.Create(file.Id, 1, blob.Id, 1, RestoreSpeed.Standard, 1, "AwsS3", null, null, "ana", null, Now.AddDays(-5));
        request.BecameReady(Now.AddDays(-4), Now.AddDays(-1));
        request.Notified(Now.AddDays(-4));
        _restores.Add(request);

        await Runner().RunAsync(Ct);

        request.Status.ShouldBe(RestoreStatus.Expired);
    }

    private RestoreRunner Runner() => new(_f.Store, _f.Stores, Options.Create(new StorageOptions()), _f.Clock, NullLoggerFactory.Instance);
}
