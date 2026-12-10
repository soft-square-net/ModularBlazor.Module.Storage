using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Events;
using soft.square.net.WebApi.Modules.Storage.UseCases.Holds;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>Holds keep files from going away; tiers move their bytes; both reach other modules as integration events.</summary>
public class HoldHandlers
{
    private readonly HandlerFixture _f = new();
    private readonly Item _root;
    private readonly List<Hold> _holds = [];
    private readonly Dictionary<string, Blob> _blobs = [];

    public HoldHandlers()
    {
        _root = _f.Put(Root(Allow(PrincipalKind.Everyone, null, StorageRights.Modify)));
        _f.Store.HoldsOfAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
            _holds.Where(h => call.Arg<IReadOnlyCollection<Guid>>().Contains(h.ItemId)).ToArray());
        _f.Store.HoldAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => _holds.FirstOrDefault(h => h.Id == call.Arg<Guid>()));
        _f.Store.HoldsByReferenceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            _holds.Where(h => h.Owner == call.ArgAt<string>(0) && h.Reference == call.ArgAt<string>(1)).ToArray());
        _f.Store.AnyHeldBelowAsync(Arg.Any<Item>(), Arg.Any<CancellationToken>()).Returns(call =>
            _f.Items.Any(i => i.Path.StartsWith(call.Arg<Item>().Path) && i.Id != call.Arg<Item>().Id && _holds.Any(h => h.ItemId == i.Id)));
        _f.Store.ItemsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
            _f.Items.Where(i => call.Arg<IReadOnlyCollection<Guid>>().Contains(i.Id)).ToArray());
        _f.Store.When(s => s.Add(Arg.Any<Hold>())).Do(call => _holds.Add(call.Arg<Hold>()));
        _f.Store.When(s => s.Remove(Arg.Any<Hold>())).Do(call => _holds.Remove(call.Arg<Hold>()));
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(call =>
            call.Arg<IReadOnlyCollection<string>>().Where(_blobs.ContainsKey).Select(k => _blobs[k]).ToArray());
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);
    }

    private Item FileWithBlob(Item folder, string name)
    {
        var file = _f.Put(File(folder, name, "ana"));
        _blobs[file.Current!.BlobKey] = Blob.Create(file.Current.BlobKey, "", file.Size, Now);
        return file;
    }

    private Task<Result<HoldDto>> PlaceAsync(Item file, int? version = null, string reference = "post:42", bool legal = false) =>
        new PlaceHoldHandler(_f.Store, _f.Caller).Handle(new PlaceHoldCommand(file.Id, version, "content", reference, "published", legal), Ct).AsTask();

    [Fact]
    public async Task AHoldIsPlacedOnceAndRaisesAnEvent()
    {
        var file = FileWithBlob(_root, "lead.jpg");

        var first = await PlaceAsync(file);
        var again = await PlaceAsync(file);

        first.IsSuccess.ShouldBeTrue();
        again.Value.Id.ShouldBe(first.Value.Id);
        _holds.Count.ShouldBe(1);
        ((IHasDomainEvents)file).TakeDomainEvents().OfType<ItemEvent>().Count(e => e.Type == StorageEventTypes.HoldPlaced).ShouldBe(1);
        (await new GetHoldsHandler(_f.Store, _f.Access, _f.Caller).Handle(new GetHoldsQuery(file.Id), Ct)).Value.Single().Owner.ShouldBe("content");
    }

    private Task<Result<HoldSyncResult>> SyncAsync(params WantedHold[] holds) =>
        new SyncHoldsHandler(_f.Store, _f.Caller).Handle(new SyncHoldsCommand("content", "post:42", holds, "published"), Ct).AsTask();

    [Fact]
    public async Task ASyncPlacesWhatIsMissingAndReleasesTheRest()
    {
        var lead = FileWithBlob(_root, "lead.jpg");
        var old = FileWithBlob(_root, "old.jpg");
        await PlaceAsync(old, 1);
        await PlaceAsync(lead, 1);
        await PlaceAsync(old, null, legal: true);

        var result = (await SyncAsync(new WantedHold(lead.Id, 1), new WantedHold(lead.Id, 1))).Value;

        result.Placed.ShouldBeEmpty(); // lead v1 was held already
        result.Released.Single().ItemId.ShouldBe(old.Id);
        _holds.Select(h => (h.ItemId, h.FileVersion, h.Legal)).ShouldBe([(lead.Id, 1, false), (old.Id, (int?)null, true)], ignoreOrder: true);

        var next = (await SyncAsync(new WantedHold(lead.Id, 1), new WantedHold(old.Id, 1))).Value;
        next.Placed.Single().ItemId.ShouldBe(old.Id);
        next.Released.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASyncReportsFilesItCannotHold()
    {
        var lead = FileWithBlob(_root, "lead.jpg");

        var result = (await SyncAsync(new WantedHold(lead.Id, 7), new WantedHold(Guid.NewGuid(), null), new WantedHold(lead.Id, 1))).Value;

        result.Placed.Single().FileVersion.ShouldBe(1);
        result.Problems.Count.ShouldBe(2);
        result.Problems.ShouldContain(p => p.FileVersion == 7 && p.Reason.Contains("no version 7"));
    }

    [Fact]
    public async Task HoldsByReferenceAreTheReverseIndexForLifecycleCallers()
    {
        var lead = FileWithBlob(_root, "lead.jpg");
        await PlaceAsync(lead, 1);
        await PlaceAsync(lead, 1, reference: "post:43");

        var found = await new GetHoldsByReferenceHandler(_f.Store, _f.Caller).Handle(new GetHoldsByReferenceQuery("Content", "post:42"), Ct);
        found.Value.Single().Reference.ShouldBe("post:42");

        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(false);
        (await new GetHoldsByReferenceHandler(_f.Store, _f.Caller).Handle(new GetHoldsByReferenceQuery("content", "post:42"), Ct))
            .Status.ShouldBe(ResultStatus.Forbidden);
        (await SyncAsync(new WantedHold(lead.Id, 1))).Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task OnlyLifecycleCallersPlaceHolds()
    {
        var file = FileWithBlob(_root, "lead.jpg");
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(false);

        (await PlaceAsync(file)).Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task AHeldFileOrAFolderAboveItCannotBeDeleted()
    {
        var folder = _f.Put(Folder(_root, "photos", "ana"));
        var file = FileWithBlob(folder, "lead.jpg");
        await PlaceAsync(file);

        var result = await new DeleteItemsHandler(_f.Store, _f.Access, _f.Caller, _f.Purger).Handle(new DeleteItemsCommand([file.Id, folder.Id]), Ct);

        result.Value.Done.ShouldBeEmpty();
        result.Value.Failed.Select(f => f.Reason).ShouldBe([HoldGuard.Kept("lead.jpg"), HoldGuard.KeptBelow("photos")]);
        file.IsDeleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ReleasingByReferenceFreesTheFileButKeepsLegalHolds()
    {
        var file = FileWithBlob(_root, "lead.jpg");
        await PlaceAsync(file);
        await PlaceAsync(file, reference: "post:42", legal: true, version: 1);

        var released = await new ReleaseHoldsHandler(_f.Store, _f.Caller).Handle(new ReleaseHoldsCommand("content", "post:42"), Ct);

        released.Value.ShouldBe(1);
        _holds.Single().Legal.ShouldBeTrue();
        (await new ReleaseHoldHandler(_f.Store, _f.Caller).Handle(new ReleaseHoldCommand(_holds[0].Id), Ct)).Status.ShouldBe(ResultStatus.Forbidden);

        _f.Scopes.HasPermissionAsync(StoragePermissions.LegalHolds, Arg.Any<CancellationToken>()).Returns(true);
        (await new ReleaseHoldHandler(_f.Store, _f.Caller).Handle(new ReleaseHoldCommand(_holds[0].Id), Ct)).IsSuccess.ShouldBeTrue();
        _holds.ShouldBeEmpty();
        ((IHasDomainEvents)file).TakeDomainEvents().OfType<ItemEvent>().Count(e => e.Type == StorageEventTypes.HoldReleased).ShouldBe(2);
    }

    [Fact]
    public async Task AHeldVersionCannotBeDeleted()
    {
        var file = FileWithBlob(_root, "lead.jpg");
        file.AddVersion(FileVersion.Create("t/acme/2026/11/second", 20, "image/jpeg", "ana", Now), "ana", Now);
        _blobs["t/acme/2026/11/second"] = Blob.Create("t/acme/2026/11/second", "", 20, Now);
        await PlaceAsync(file, version: 1);

        var result = await new DeleteVersionHandler(_f.Store, _f.Access, _f.Caller, _f.Purger).Handle(new DeleteVersionCommand(file.Id, 1), Ct);

        result.Status.ShouldBe(ResultStatus.Conflict);
        file.Versions.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TheRetentionPrunesOldVersionsButNotHeldOnes()
    {
        var file = FileWithBlob(_root, "lead.jpg");
        for (var i = 2; i <= 4; i++)
        {
            var key = $"t/acme/2026/11/v{i}";
            _blobs[key] = Blob.Create(key, "", 10, Now);
            file.AddVersion(FileVersion.Create(key, 10, "image/jpeg", "ana", Now.AddDays(i)), "ana", Now.AddDays(i));
        }
        await PlaceAsync(file, version: 1);
        _f.Store.FilesWithEarlierVersionsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<int>(), Arg.Any<DateTimeOffset?>(), Arg.Any<int>(),
            Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<IReadOnlyCollection<Guid>>(0).Contains(file.Id) ? [] : new[] { file });
        var options = new StorageOptions();
        options.Default.KeepVersions = 2;
        var pruner = new VersionPruner(_f.Store, _f.Tenant, _f.Clock, Options.Create(options));

        (await pruner.PruneAsync(Ct, 5)).ShouldBe(1);

        file.Versions.Select(v => v.Number).Order().ShouldBe([1, 3, 4]); // 2 went; 1 is held; 3 and 4 are the newest two
        _blobs["t/acme/2026/11/v2"].References.ShouldBe(0);
    }

    [Fact]
    public async Task ATierMoveIsAskedForOnlyWhenTheTierIsConfigured()
    {
        var file = FileWithBlob(_root, "lead.jpg");
        var work = Substitute.For<IStorageWork>();
        var options = new StorageOptions();

        var refused = await new SetTierHandler(_f.Store, _f.Caller, _f.Tenant, Options.Create(options), work, _f.Stores)
            .Handle(new SetTierCommand([file.Id], StorageTier.Archive), Ct);
        refused.Status.ShouldBe(ResultStatus.Invalid);

        options.Default.Archive = new TierPlacement { Connection = "archive", Bucket = "cold" };
        var asked = await new SetTierHandler(_f.Store, _f.Caller, _f.Tenant, Options.Create(options), work, _f.Stores)
            .Handle(new SetTierCommand([file.Id], StorageTier.Archive), Ct);

        asked.Value.Done.Count.ShouldBe(1);
        _blobs[file.Current!.BlobKey].TargetTier.ShouldBe(StorageTier.Archive);
        work.Received(1).Notify("acme");
    }

    [Fact]
    public async Task TheMoverCopiesSwitchesAndDeletesTheOldCopy()
    {
        var file = FileWithBlob(_root, "lead.jpg");
        var blob = _blobs[file.Current!.BlobKey];
        blob.RequestTier(StorageTier.Cool);
        var options = new StorageOptions();
        options.Default.Cool = new TierPlacement { Connection = "cool", Bucket = "ia" };
        _f.Store.BlobsToMoveAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([blob]);
        _f.Store.FilesWithBlobAsync(blob.Id, Arg.Any<CancellationToken>()).Returns([file]);
        var hot = Substitute.For<soft.square.net.WebApi.Modules.Storage.UseCases.Blobs.IBlobStore>();
        var cool = Substitute.For<soft.square.net.WebApi.Modules.Storage.UseCases.Blobs.IBlobStore>();
        _f.Stores.Get("").Returns(hot);
        _f.Stores.Get("cool|ia|").Returns(cool);
        hot.OpenAsync(blob.Id, Arg.Any<CancellationToken>()).Returns(new soft.square.net.WebApi.Modules.Storage.UseCases.Blobs.BlobContent(new MemoryStream(new byte[10]), 10));

        var moved = await new TierMover(_f.Store, _f.Stores, _f.Tenant, Options.Create(options), _f.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).MoveAsync(Ct);

        moved.ShouldBe(1);
        blob.Tier.ShouldBe(StorageTier.Cool);
        blob.Location.ShouldBe("cool|ia|");
        blob.TargetTier.ShouldBeNull();
        await cool.Received(1).CompleteUploadAsync(blob.Id, Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>>(), 10, Arg.Any<CancellationToken>());
        await hot.Received(1).DeleteAsync(blob.Id, Arg.Any<CancellationToken>());
        ((IHasDomainEvents)file).TakeDomainEvents().OfType<ItemEvent>().Single(e => e.Type == StorageEventTypes.Tiered).Detail.ShouldBe("Cool");
    }

    [Fact]
    public async Task TheFeedWriterPublishesWhatOtherModulesNeed()
    {
        var events = Substitute.For<IIntegrationEvents>();
        var writer = new ItemEventWriter(_f.Store, events);
        var id = Guid.NewGuid();

        await writer.HandleAsync(new ItemEvent(StorageEventTypes.HoldPlaced, id, ItemKind.File, "lead.jpg", null, 1, "content", Now, "content post:42"), Ct);
        await writer.HandleAsync(new ItemEvent(StorageEventTypes.Renamed, id, ItemKind.File, "lead.jpg", null, 1, "ana", Now, "old.jpg"), Ct);

        events.Received(1).Publish(StorageIntegration.HoldChanged, Arg.Is<StorageItemChanged>(d => d.Change == "hold.placed" && d.ItemId == id), $"item:{id:D}");
        events.ReceivedCalls().Count().ShouldBe(1); // renames stay in the feed only
        _f.Store.Received(2).Add(Arg.Any<StorageEvent>());
    }

    [Fact]
    public async Task AFirstUploadPublishesFileCreatedAndAFolderPublishesNothing()
    {
        var events = Substitute.For<IIntegrationEvents>();
        var writer = new ItemEventWriter(_f.Store, events);
        var file = Guid.NewGuid();
        var folder = Guid.NewGuid();

        await writer.HandleAsync(new ItemEvent(StorageEventTypes.Created, file, ItemKind.File, "lead.jpg", null, 1, "ana", Now), Ct);
        await writer.HandleAsync(new ItemEvent(StorageEventTypes.Created, folder, ItemKind.Folder, "Photos", null, null, "ana", Now), Ct);
        await writer.HandleAsync(new ItemEvent(StorageEventTypes.Versioned, file, ItemKind.File, "lead.jpg", null, 2, "ana", Now), Ct);

        events.Received(1).Publish(StorageIntegration.FileCreated, Arg.Is<StorageItemChanged>(d => d.ItemId == file && d.FileVersion == 1), $"item:{file:D}");
        events.Received(1).Publish(StorageIntegration.FileVersioned, Arg.Is<StorageItemChanged>(d => d.ItemId == file && d.FileVersion == 2), $"item:{file:D}");
        events.ReceivedCalls().Count().ShouldBe(2);
    }
}
