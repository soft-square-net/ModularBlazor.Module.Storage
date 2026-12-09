using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using Microsoft.EntityFrameworkCore;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>The queries behind a tenant's move, on a real database.</summary>
public sealed class MoveStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private readonly StorageDatabase _database = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _database.Dispose();

    private static Blob Blob(string location, long size, int minute = 0) =>
        Core.BlobAggregate.Blob.Create($"t/acme/2026/12/{Guid.NewGuid():N}", location, size, Now.AddMinutes(minute));

    private async Task SeedAsync(params Blob[] blobs)
    {
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        foreach (var blob in blobs) store.Add(blob);
        await store.SaveAsync(Ct);
    }

    [Fact]
    public async Task BlobsOutsideAreCountedByWhereTheyAre()
    {
        var gone = Blob("minio|old|", 4);
        gone.Release(); // nobody uses it: the garbage collector's, not the move's
        var waiting = Blob("minio|old|", 8);
        waiting.RequestTier(StorageTier.Cool); // a tier move will put it where its tier says
        await SeedAsync(Blob("minio|old|", 100), Blob("minio|old|", 50), Blob("", 7), Blob("minio|new|", 999), gone, waiting);

        await using var db = _database.For("acme");
        var outside = await new StorageStore(db).BlobsOutsideAsync(StorageTier.Hot, "minio|new|", Ct);

        outside.OrderBy(o => o.Location).ShouldBe([new BlobsAt("", 1, 7), new BlobsAt("minio|old|", 2, 150)]);
    }

    [Fact]
    public async Task TheModulesDiskIsTheEmptyLocation()
    {
        await SeedAsync(Blob("", 7), Blob("minio|old|", 100));

        await using var db = _database.For("acme");
        var store = new StorageStore(db);

        (await store.BlobsOutsideAsync(StorageTier.Hot, "", Ct)).ShouldBe([new BlobsAt("minio|old|", 1, 100)]); // the disk is the target
        (await store.BlobsOutsideAsync(StorageTier.Hot, "minio|old|", Ct)).ShouldBe([new BlobsAt("", 1, 7)]);
    }

    [Fact]
    public async Task OtherTenantsAndOtherTiersAreNotSeen()
    {
        await SeedAsync(Blob("minio|old|", 1));
        await using (var other = _database.For("globex"))
        {
            var store = new StorageStore(other);
            store.Add(Blob("minio|old|", 1000));
            await store.SaveAsync(Ct);
        }

        await using var db = _database.For("acme");
        var store2 = new StorageStore(db);
        (await store2.BlobsOutsideAsync(StorageTier.Hot, "minio|new|", Ct)).ShouldBe([new BlobsAt("minio|old|", 1, 1)]);
        (await store2.BlobsOutsideAsync(StorageTier.Cool, "minio|cool|", Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ABatchIsTheOldestFirstAndCanBeLimitedToASource()
    {
        var a = Blob("minio|old|", 1, minute: 2);
        var b = Blob("", 1, minute: 1);
        var c = Blob("minio|other|", 1, minute: 3);
        await SeedAsync(a, b, c, Blob("minio|new|", 1));

        await using var db = _database.For("acme");
        var store = new StorageStore(db);

        (await store.BlobsToRelocateAsync(StorageTier.Hot, "minio|new|", null, 2, Ct)).Select(x => x.Id).ShouldBe([b.Id, a.Id]);
        (await store.BlobsToRelocateAsync(StorageTier.Hot, "minio|new|", "minio|other|", 10, Ct)).Select(x => x.Id).ShouldBe([c.Id]);
        (await store.BlobsToRelocateAsync(StorageTier.Hot, "minio|new|", "", 10, Ct)).Select(x => x.Id).ShouldBe([b.Id]); // "" is the disk
    }

    [Fact]
    public async Task OneMoveIsActiveAtATimeAndTheLatestIsKept()
    {
        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            (await store.ActiveMoveJobAsync(Ct)).ShouldBeNull();
            (await store.LatestMoveJobAsync(Ct)).ShouldBeNull();
            var first = MoveJob.Start(null, false, 3, 300, "root", Now);
            first.Cancel(Now.AddMinutes(1));
            var second = MoveJob.Start("minio|old|", true, 5, 500, "root", Now.AddMinutes(2));
            store.Add(first);
            store.Add(second);
            await store.SaveAsync(Ct);
        }
        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            var active = await store.ActiveMoveJobAsync(Ct);
            active.ShouldNotBeNull();
            (active.Status, active.Source, active.KeepOldCopies, active.Total).ShouldBe((MoveStatus.Running, "minio|old|", true, 5));

            active.Pause(Now.AddMinutes(3));
            await store.SaveAsync(Ct);
            (await store.ActiveMoveJobAsync(Ct))!.Status.ShouldBe(MoveStatus.Paused); // paused is still the active one

            active.Cancel(Now.AddMinutes(4));
            await store.SaveAsync(Ct);
            (await store.ActiveMoveJobAsync(Ct)).ShouldBeNull();
            (await store.LatestMoveJobAsync(Ct))!.Id.ShouldBe(active.Id); // the last one, ended
        }
        await using (var other = _database.For("globex"))
            (await new StorageStore(other).LatestMoveJobAsync(Ct)).ShouldBeNull();
    }
}

/// <summary>
/// The mover with real stores and a real database: the local disk and two buckets on MinIO. A tenant's blobs written
/// elsewhere end up where its placement says, byte for byte, and the old copies are gone.
/// </summary>
public sealed class MoveOnMinioTests : IClassFixture<MinioServer>, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private readonly MinioServer _minio;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "storage-move-" + Guid.NewGuid().ToString("N"));
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly StorageDatabase _database = new();
    private readonly BlobStores? _stores;
    private readonly StorageOptions _options;
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string OldBucket => $"move-old-{_run}";
    private string NewBucket => $"move-new-{_run}";
    private string OldLocation => $"test|{OldBucket}|";
    private string Hot => BlobLocations.Of(_options.PlacementOf("acme"));

    public MoveOnMinioTests(MinioServer minio)
    {
        _minio = minio;
        _options = new StorageOptions { Default = new BlobPlacement { Connection = "test", Bucket = NewBucket, Prefix = "acme/" } };
        var acme = new TenantInfo("acme", "acme", TenantStatus.Active, [], "", "");
        _tenant.Required.Returns(acme);
        if (minio.Url is null) return;
        var connections = new BlobConnectionsOptions();
        connections.Connections["test"] = new BlobConnectionOptions
        {
            ServiceUrl = minio.Url, AccessKey = minio.AccessKey, SecretKey = minio.SecretKey, ForcePathStyle = true, CreateBucket = true
        };
        _stores = new BlobStores(Options.Create(new LocalBlobOptions { Root = _root }), Options.Create(connections));
    }

    public void Dispose()
    {
        _stores?.Dispose();
        _database.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private BlobStores Stores => _stores ?? throw new InvalidOperationException();

    /// <summary>A blob with random bytes written to <paramref name="location"/>, saved in the database.</summary>
    private async Task<(Blob Blob, byte[] Bytes)> WriteAsync(string location, int size, bool thumbnail = false)
    {
        var bytes = new byte[size];
        Random.Shared.NextBytes(bytes);
        var blob = Blob.Create($"t/acme/2026/12/{Guid.NewGuid():N}", location, size, Now);
        await BlobWrites.PutAsync(Stores.Get(location), blob.Id, "application/octet-stream", bytes, Ct);
        if (thumbnail)
        {
            blob.ThumbnailMade(true);
            await BlobWrites.PutAsync(Stores.Get(location), blob.ThumbnailKey, "image/webp", [9, 8, 7], Ct);
        }
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        store.Add(blob);
        await store.SaveAsync(Ct);
        return (blob, bytes);
    }

    private async Task StartJobAsync(bool keepOldCopies = false)
    {
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        var plan = await MovePlans.PlanAsync(store, StoragePlacements.Merge(_options.PlacementOf("acme"), null), Ct);
        store.Add(MoveJob.Start(null, keepOldCopies, plan.Blobs, plan.Bytes, "root", Now));
        await store.SaveAsync(Ct);
    }

    /// <summary>One round of the processor's move step, in a fresh context like a new request or restart.</summary>
    private async Task<RelocationRound> RoundAsync()
    {
        await using var db = _database.For("acme");
        return await new RelocationMover(new StorageStore(db), Stores, _tenant, Options.Create(_options), TimeProvider.System, NullLoggerFactory.Instance)
            .RelocateAsync(Ct);
    }

    private async Task<byte[]?> ReadAsync(string location, string key)
    {
        var content = await Stores.Get(location).OpenAsync(key, Ct);
        if (content is null) return null;
        await using (content.Stream)
        {
            using var copy = new MemoryStream();
            await content.Stream.CopyToAsync(copy, Ct);
            return copy.ToArray();
        }
    }

    private async Task<Blob> ReloadAsync(string key)
    {
        await using var db = _database.For("acme");
        return await db.Blobs.AsNoTracking().SingleAsync(b => b.Id == key, Ct);
    }

    [Fact]
    public async Task FilesMoveFromTheDiskAndFromAnotherBucketIntoThePlacement()
    {
        _minio.Require();
        var fromDisk = await WriteAsync("", 1500);
        var fromBucket = await WriteAsync(OldLocation, S3BlobStore.S3MinPartSize + 123); // two parts on S3
        var withThumbnail = await WriteAsync(OldLocation, 300, thumbnail: true);
        var inPlace = await WriteAsync(Hot, 80);
        await StartJobAsync();

        RelocationRound round;
        var rounds = 0;
        do { round = await RoundAsync(); rounds++; } while (round.Active && rounds < 10);

        foreach (var (blob, bytes) in new[] { fromDisk, fromBucket, withThumbnail, inPlace })
        {
            (await ReloadAsync(blob.Id)).Location.ShouldBe(Hot);
            (await ReadAsync(Hot, blob.Id)).ShouldBe(bytes); // byte for byte
        }
        (await ReadAsync(Hot, withThumbnail.Blob.ThumbnailKey)).ShouldBe([9, 8, 7]);
        (await ReadAsync("", fromDisk.Blob.Id)).ShouldBeNull(); // the old copies are gone
        (await ReadAsync(OldLocation, fromBucket.Blob.Id)).ShouldBeNull();
        (await ReadAsync(OldLocation, withThumbnail.Blob.Id)).ShouldBeNull();
        (await ReadAsync(OldLocation, withThumbnail.Blob.ThumbnailKey)).ShouldBeNull();

        await using var db = _database.For("acme");
        var job = (await new StorageStore(db).LatestMoveJobAsync(Ct))!;
        (job.Status, job.Moved, job.Total).ShouldBe((MoveStatus.Completed, 3, 3));
        job.MovedBytes.ShouldBe(1500 + S3BlobStore.S3MinPartSize + 123 + 300);
        (await db.Set<StorageEvent>().Where(e => e.Type == StorageEventTypes.MoveFinished).SingleAsync(Ct)).Detail.ShouldStartWith("completed:");
    }

    [Fact]
    public async Task AMoveGoesOnWhereItStoppedAfterARestart()
    {
        _minio.Require();
        var written = new List<(Blob Blob, byte[] Bytes)>();
        for (var i = 0; i < RelocationMover.Batch + 2; i++) written.Add(await WriteAsync("", 200 + i));
        await StartJobAsync();

        var first = await RoundAsync();
        await using (var db = _database.For("acme"))
            (await new StorageStore(db).ActiveMoveJobAsync(Ct))!.Moved.ShouldBe(RelocationMover.Batch);
        first.ShouldBe(new RelocationRound(RelocationMover.Batch, true));

        // a new context (and mover) for every round: nothing is kept in memory between them
        (await RoundAsync()).ShouldBe(new RelocationRound(2, true));
        (await RoundAsync()).ShouldBe(new RelocationRound(0, false));

        foreach (var (blob, bytes) in written) (await ReadAsync(Hot, blob.Id)).ShouldBe(bytes);
        await using var check = _database.For("acme");
        (await new StorageStore(check).LatestMoveJobAsync(Ct))!.Status.ShouldBe(MoveStatus.Completed);
    }

    [Fact]
    public async Task KeepingOldCopiesLeavesThemWhereTheyAre()
    {
        _minio.Require();
        var file = await WriteAsync(OldLocation, 400);
        await StartJobAsync(keepOldCopies: true);

        await RoundAsync();

        (await ReloadAsync(file.Blob.Id)).Location.ShouldBe(Hot);
        (await ReadAsync(Hot, file.Blob.Id)).ShouldBe(file.Bytes);
        (await ReadAsync(OldLocation, file.Blob.Id)).ShouldBe(file.Bytes);
    }

    [Fact]
    public async Task TheChecksumOfWhatWasWrittenMatchesTheOriginal()
    {
        _minio.Require();
        var file = await WriteAsync("", 5000);
        await StartJobAsync();

        await RoundAsync();

        var moved = await ReadAsync(Hot, file.Blob.Id);
        Convert.ToHexString(SHA256.HashData(moved!)).ShouldBe(Convert.ToHexString(SHA256.HashData(file.Bytes)));
    }
}
