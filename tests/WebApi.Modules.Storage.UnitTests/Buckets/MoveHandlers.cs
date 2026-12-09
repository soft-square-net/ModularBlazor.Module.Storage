using Mediator;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Buckets;

/// <summary>Starting, controlling and doing a tenant's move of its files to its placement.</summary>
public sealed class MoveHandlers
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private const string Old = "minio|old|";
    private readonly HandlerFixture _f = new(me: "root");
    private readonly StorageOptions _options = new() { Default = new BlobPlacement { Connection = "minio", Bucket = "new" } };
    private readonly string _hot;
    private readonly IStorageWork _work = Substitute.For<IStorageWork>();
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly MemoryBlobStore _old = new();
    private readonly MemoryBlobStore _new = new();
    private readonly List<object> _added = [];
    private static CancellationToken Ct => HandlerFixture.Ct;

    public MoveHandlers()
    {
        _hot = BlobLocations.Of(_options.PlacementOf("acme"));
        _f.Stores.Get(Old).Returns(_old);
        _f.Stores.Get(_hot).Returns(_new);
        _f.Store.When(s => s.Add(Arg.Any<StorageEvent>())).Do(call => _added.Add(call.Arg<StorageEvent>()));
        _f.Store.When(s => s.Add(Arg.Any<MoveJob>())).Do(call => _added.Add(call.Arg<MoveJob>()));
        _f.Store.BlobsOutsideAsync(Arg.Any<StorageTier>(), Arg.Any<string>(), Ct).Returns([]);
        _f.Store.BlobsToRelocateAsync(Arg.Any<StorageTier>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<int>(), Ct).Returns([]);
        _sender.Send(Arg.Any<GetMoveQuery>(), Arg.Any<CancellationToken>()).Returns(new MoveDto("acme", new MovePlanDto(0, 0, [], []), null));
    }

    private BucketAudit Audit => new(_f.Scopes, NullLoggerFactory.Instance);

    private StartMoveHandler Start() => new(_f.Store, _f.Tenant, Options.Create(_options), Audit, _f.Clock, _work, _sender);

    private ControlMoveHandler Control() => new(_f.Store, _f.Tenant, Audit, _f.Clock, _work, _sender);

    private RelocationMover Mover() => new(_f.Store, _f.Stores, _f.Tenant, Options.Create(_options), _f.Clock, NullLoggerFactory.Instance);

    private static MoveJob Job(string? source = null, bool keep = false, long total = 2) => MoveJob.Start(source, keep, total, total * 100, "root", Now);

    private void FilesElsewhere(long count, long bytes) =>
        _f.Store.BlobsOutsideAsync(StorageTier.Hot, _hot, Ct).Returns([new BlobsAt(Old, count, bytes)]);

    private Blob BlobInOld(string name, byte[]? bytes = null)
    {
        var content = bytes ?? new byte[100];
        if (bytes is null) Random.Shared.NextBytes(content);
        var blob = Blob.Create($"t/acme/2026/12/{name}", Old, content.Length, Now);
        _old.Blobs[blob.Id] = content;
        return blob;
    }

    private void Serve(params Blob[] blobs) =>
        _f.Store.BlobsToRelocateAsync(StorageTier.Hot, _hot, Arg.Any<string?>(), Arg.Any<int>(), Ct).Returns(blobs);

    // ---- starting and controlling

    [Fact]
    public async Task AMoveStartsForTheFilesThatAreElsewhere()
    {
        FilesElsewhere(7, 7000);

        var result = await Start().Handle(new StartMoveCommand(null, KeepOldCopies: false), Ct);

        result.IsSuccess.ShouldBeTrue();
        var job = _added.OfType<MoveJob>().Single();
        (job.Total, job.TotalBytes, job.Status, job.StartedBy).ShouldBe((7, 7000, MoveStatus.Running, "root"));
        _added.OfType<StorageEvent>().Single().Type.ShouldBe(StorageEventTypes.MoveStarted);
        await _f.Store.Received().SaveAsync(Ct);
        _work.Received(1).Notify("acme");
    }

    [Fact]
    public async Task OnlyOneMoveAtATime()
    {
        _f.Store.ActiveMoveJobAsync(Ct).Returns(Job());
        FilesElsewhere(7, 7000);

        var result = await Start().Handle(new StartMoveCommand(null, false), Ct);

        result.Status.ShouldBe(ResultStatus.Conflict);
        _added.ShouldBeEmpty();
    }

    [Fact]
    public async Task NothingToMoveIsSaidSo()
    {
        var result = await Start().Handle(new StartMoveCommand(null, false), Ct);

        result.Status.ShouldBe(ResultStatus.Invalid);
        result.ValidationErrors.Single().ErrorMessage.ShouldContain("nothing to move");
    }

    [Fact]
    public async Task AMoveCanBeLimitedToOneLocationThatHasFiles()
    {
        FilesElsewhere(7, 7000);

        (await Start().Handle(new StartMoveCommand("minio|elsewhere|", false), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await Start().Handle(new StartMoveCommand(Old, true), Ct)).IsSuccess.ShouldBeTrue();

        var job = _added.OfType<MoveJob>().Single();
        (job.Source, job.KeepOldCopies, job.Total).ShouldBe((Old, true, 7));
        _added.OfType<StorageEvent>().Single().Detail.ShouldContain($"from {Old}");
    }

    [Fact]
    public async Task PausingResumingAndCancellingAreAuditedInTheFeed()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);

        (await Control().Handle(new ControlMoveCommand(MoveControl.Pause), Ct)).IsSuccess.ShouldBeTrue();
        job.Status.ShouldBe(MoveStatus.Paused);
        _work.DidNotReceive().Notify(Arg.Any<string>());

        (await Control().Handle(new ControlMoveCommand(MoveControl.Resume), Ct)).IsSuccess.ShouldBeTrue();
        job.Status.ShouldBe(MoveStatus.Running);
        _work.Received(1).Notify("acme"); // the processor is woken to carry on

        (await Control().Handle(new ControlMoveCommand(MoveControl.Cancel), Ct)).IsSuccess.ShouldBeTrue();
        job.Status.ShouldBe(MoveStatus.Cancelled);

        _added.OfType<StorageEvent>().Select(e => e.Detail).ShouldBe(["paused: 0/2 files", "resumed: 0/2 files", "cancelled: 0/2 files"]);
        _added.OfType<StorageEvent>().ShouldAllBe(e => e.Type == StorageEventTypes.MoveChanged && e.By == "root");
    }

    [Fact]
    public async Task ThereIsNothingToControlWithoutAMove()
    {
        (await Control().Handle(new ControlMoveCommand(MoveControl.Pause), Ct)).Status.ShouldBe(ResultStatus.NotFound);

        _f.Store.ActiveMoveJobAsync(Ct).Returns(Job());
        (await Control().Handle(new ControlMoveCommand(MoveControl.Resume), Ct)).Status.ShouldBe(ResultStatus.Conflict); // it is running
    }

    // ---- the mover

    [Fact]
    public async Task ACopyIsVerifiedSwitchedAndOnlyThenTheOldOneIsDeleted()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        var blob = BlobInOld("a");
        var original = _old.Blobs[blob.Id];
        Serve(blob);

        var round = await Mover().RelocateAsync(Ct);

        round.ShouldBe(new RelocationRound(1, true));
        blob.Location.ShouldBe(_hot);
        _new.Blobs[blob.Id].ShouldBe(original);
        _old.Deleted.ShouldBe([blob.Id]);
        (job.Moved, job.MovedBytes).ShouldBe((1, 100));
    }

    [Fact]
    public async Task TheOldCopyServesUntilTheSwitchIsSaved()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        var blob = BlobInOld("a");
        Serve(blob);
        string? locationAtFirstSave = null;
        var oldDeletedAtFirstSave = true;
        _f.Store.When(s => s.SaveAsync(Ct)).Do(_ =>
        {
            if (locationAtFirstSave is not null) return;
            locationAtFirstSave = blob.Location;
            oldDeletedAtFirstSave = _old.Deleted.Count > 0;
        });

        await Mover().RelocateAsync(Ct);

        locationAtFirstSave.ShouldBe(_hot);      // the switch is what the first save carries
        oldDeletedAtFirstSave.ShouldBeFalse();   // and nothing was deleted before it
    }

    [Fact]
    public async Task OldCopiesStayWhenTheJobKeepsThem()
    {
        _f.Store.ActiveMoveJobAsync(Ct).Returns(Job(keep: true));
        var blob = BlobInOld("a");
        Serve(blob);

        await Mover().RelocateAsync(Ct);

        blob.Location.ShouldBe(_hot);
        _old.Deleted.ShouldBeEmpty();
        _old.Blobs.ShouldContainKey(blob.Id);
    }

    [Fact]
    public async Task TheThumbnailGoesWithTheBlob()
    {
        _f.Store.ActiveMoveJobAsync(Ct).Returns(Job());
        var blob = BlobInOld("img");
        blob.ThumbnailMade(true);
        _old.Blobs[blob.ThumbnailKey] = [1, 2, 3];
        Serve(blob);

        await Mover().RelocateAsync(Ct);

        _new.Blobs[blob.ThumbnailKey].ShouldBe([1, 2, 3]);
        _old.Deleted.ShouldBe([blob.Id, blob.ThumbnailKey], ignoreOrder: true);
    }

    [Fact]
    public async Task ADamagedCopyIsNeverSwitchedToAndNothingIsDeleted()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        var blob = BlobInOld("a");
        Serve(blob);
        _new.OnRead = (_, bytes) => { var damaged = bytes.ToArray(); damaged[10] ^= 0xFF; return damaged; }; // same size, one byte differs

        var round = await Mover().RelocateAsync(Ct);

        round.Moved.ShouldBe(0);
        blob.Location.ShouldBe(Old);
        _old.Deleted.ShouldBeEmpty();
        _old.Blobs.ShouldContainKey(blob.Id);
        (job.Moved, job.StalledRounds).ShouldBe((0, 1));
        job.LastError.ShouldContain("checksum");
    }

    [Fact]
    public async Task AShortCopyIsNeverSwitchedTo()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        var blob = BlobInOld("a");
        Serve(blob);
        _new.OnRead = (_, bytes) => bytes[..50];

        await Mover().RelocateAsync(Ct);

        blob.Location.ShouldBe(Old);
        _old.Deleted.ShouldBeEmpty();
        job.LastError.ShouldContain("50 bytes");
    }

    [Fact]
    public async Task AnOriginalThatIsMissingOrWrongSizedIsNotCopiedBlindly()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        var missing = BlobInOld("gone");
        _old.Blobs.Remove(missing.Id);
        var wrong = BlobInOld("wrong");
        _old.Blobs[wrong.Id] = new byte[40]; // the database says 100
        Serve(missing, wrong);

        var round = await Mover().RelocateAsync(Ct);

        round.Moved.ShouldBe(0);
        missing.Location.ShouldBe(Old);
        wrong.Location.ShouldBe(Old);
        _new.Blobs.ShouldBeEmpty();
        _old.Deleted.ShouldBeEmpty();
    }

    [Fact]
    public async Task OneBadFileDoesNotStopTheOthers()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        var bad = BlobInOld("bad");
        _old.Blobs.Remove(bad.Id);
        var good = BlobInOld("good");
        Serve(bad, good);

        var round = await Mover().RelocateAsync(Ct);

        round.ShouldBe(new RelocationRound(1, true));
        good.Location.ShouldBe(_hot);
        bad.Location.ShouldBe(Old);
        (job.Moved, job.StalledRounds).ShouldBe((1, 0));
    }

    [Fact]
    public async Task ThreeRoundsWithoutProgressStopTheMoveWithAFeedEntry()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        var blob = BlobInOld("a");
        Serve(blob);
        _new.FailWrites = true;

        var rounds = new List<RelocationRound>();
        for (var i = 0; i < 4; i++) rounds.Add(await Mover().RelocateAsync(Ct));

        job.Status.ShouldBe(MoveStatus.Failed);
        rounds.Select(r => r.Active).ShouldBe([true, true, false, false]); // a failed job is left alone until someone resumes it
        job.LastError.ShouldContain("The store is down.");
        var finished = _added.OfType<StorageEvent>().Single();
        finished.Type.ShouldBe(StorageEventTypes.MoveFinished);
        finished.Detail.ShouldStartWith("failed:");
        blob.Location.ShouldBe(Old);
    }

    [Fact]
    public async Task WhenNothingIsLeftTheMoveCompletes()
    {
        var job = Job();
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        job.Progressed(2, 200, Now);

        var round = await Mover().RelocateAsync(Ct);

        round.ShouldBe(new RelocationRound(0, false));
        job.Status.ShouldBe(MoveStatus.Completed);
        var finished = _added.OfType<StorageEvent>().Single();
        (finished.Type, finished.Detail).ShouldBe((StorageEventTypes.MoveFinished, "completed: 2/2 files, 200 bytes"));
    }

    [Fact]
    public async Task APausedOrMissingMoveDoesNothing()
    {
        (await Mover().RelocateAsync(Ct)).ShouldBe(new RelocationRound(0, false));

        var job = Job();
        job.Pause(Now);
        _f.Store.ActiveMoveJobAsync(Ct).Returns(job);
        Serve(BlobInOld("a"));

        (await Mover().RelocateAsync(Ct)).ShouldBe(new RelocationRound(0, false));
        _new.Blobs.ShouldBeEmpty();
    }

    [Fact]
    public async Task AJobLimitedToALocationOnlyAsksForThatLocation()
    {
        _f.Store.ActiveMoveJobAsync(Ct).Returns(Job(source: Old));
        Serve();

        await Mover().RelocateAsync(Ct);

        await _f.Store.Received().BlobsToRelocateAsync(StorageTier.Hot, _hot, Old, Arg.Any<int>(), Ct);
    }

    [Fact]
    public async Task ABatchIsAtMostTenFiles()
    {
        _f.Store.ActiveMoveJobAsync(Ct).Returns(Job(total: 50));
        Serve();

        await Mover().RelocateAsync(Ct);

        await _f.Store.Received().BlobsToRelocateAsync(StorageTier.Hot, _hot, null, RelocationMover.Batch, Ct);
        RelocationMover.Batch.ShouldBe(10);
    }
}
