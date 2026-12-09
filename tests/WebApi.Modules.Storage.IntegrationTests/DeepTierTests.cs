using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Holds;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Restores;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>
/// The Deep tier and its restore flow on a real S3 server (MinIO in Docker). MinIO has no GLACIER / DEEP_ARCHIVE classes and no
/// restore API, so the archive behaviour is <b>simulated</b>: the connection named "glacier" is MinIO underneath, wrapped so that it
/// reports the class GLACIER, refuses to read an object until a restore the test's clock has run through is done, and answers
/// <c>GetRestore</c> like S3 does (archived, in progress, restored until a date). What is real: the bytes in MinIO buckets, the
/// mover, the database, the restore runner. What is not: S3's own restore (no real Glacier, no ILM transition to a remote tier).
/// </summary>
public sealed class DeepTierTests : IClassFixture<MinioServer>, IDisposable
{
    private readonly MinioServer _minio;
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly StorageDatabase _database = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly BlobStores? _real;
    private readonly SimulatedGlacier? _stores;
    private readonly StorageOptions _options;
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Hot => $"test|hot-{_run}|";

    public DeepTierTests(MinioServer minio)
    {
        _minio = minio;
        var acme = new TenantInfo("acme", "acme", TenantStatus.Active, [], "", "");
        _tenant.Required.Returns(acme);
        _options = new StorageOptions { Default = new BlobPlacement { Connection = "test", Bucket = $"hot-{_run}" } };
        _options.Default.Deep = new TierPlacement { Connection = "glacier", Bucket = $"deep-{_run}" };
        if (minio.Url is null) return;
        var connections = new BlobConnectionsOptions();
        foreach (var name in new[] { "test", "glacier" })
            connections.Connections[name] = new BlobConnectionOptions
            {
                ServiceUrl = minio.Url, AccessKey = minio.AccessKey, SecretKey = minio.SecretKey, ForcePathStyle = true, CreateBucket = true
            };
        _real = new BlobStores(Options.Create(new LocalBlobOptions { Root = Path.Combine(Path.GetTempPath(), "storage-deep-" + _run) }), Options.Create(connections));
        _stores = new SimulatedGlacier(_real, _clock, TimeSpan.FromHours(4));
    }

    public void Dispose()
    {
        _real?.Dispose();
        _database.Dispose();
    }

    private async Task<Blob> WriteHotAsync(byte[] bytes)
    {
        var blob = Blob.Create($"t/acme/2026/12/{Guid.NewGuid():N}", Hot, bytes.Length, _clock.GetUtcNow());
        await BlobWrites.PutAsync(_stores!.Get(Hot), blob.Id, "application/octet-stream", bytes, Ct);
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        store.Add(blob);
        await store.SaveAsync(Ct);
        return blob;
    }

    private async Task<int> MoveAsync(string key, StorageTier tier)
    {
        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            (await store.BlobsAsync([key], Ct)).Single().RequestTier(tier);
            await store.SaveAsync(Ct);
        }
        await using var db2 = _database.For("acme");
        return await new TierMover(new StorageStore(db2), _stores!, _tenant, Options.Create(_options), _clock, NullLoggerFactory.Instance).MoveAsync(Ct);
    }

    private async Task RunRestoresAsync()
    {
        await using var db = _database.For("acme");
        await new RestoreRunner(new StorageStore(db), _stores!, Options.Create(_options), _clock, NullLoggerFactory.Instance).RunAsync(Ct);
    }

    private async Task<Blob> BlobAsync(string key)
    {
        await using var db = _database.For("acme");
        return await db.Blobs.AsNoTracking().SingleAsync(b => b.Id == key, Ct);
    }

    private async Task<RestoreRequest> RestoreAsync(Guid id)
    {
        await using var db = _database.For("acme");
        return await db.RestoreRequests.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
    }

    private async Task<byte[]?> ReadAsync(string location, string key)
    {
        var content = await _real!.Get(location).OpenAsync(key, Ct);
        if (content is null) return null;
        await using (content.Stream)
        {
            using var copy = new MemoryStream();
            await content.Stream.CopyToAsync(copy, Ct);
            return copy.ToArray();
        }
    }

    [Fact]
    public async Task AFileMovedToDeepNeedsARestoreAndCanBeRestoredAndMovedBack()
    {
        _minio.Require();
        var bytes = new byte[40_000];
        Random.Shared.NextBytes(bytes);
        var blob = await WriteHotAsync(bytes);

        // Hot -> Deep on a GLACIER connection: the bytes are in the deep bucket and need a restore.
        (await MoveAsync(blob.Id, StorageTier.Deep)).ShouldBe(1);
        var deep = await BlobAsync(blob.Id);
        (deep.Tier, deep.RestoreRequired).ShouldBe((StorageTier.Deep, true));
        deep.Location.ShouldStartWith("glacier|");
        await Should.ThrowAsync<InvalidOperationException>(() => _stores!.Get(deep.Location!).OpenAsync(blob.Id, Ct));
        (await _stores!.Get(deep.Location!).GetRestoreAsync(blob.Id, Ct)).State.ShouldBe(ObjectRestoreState.Archived);

        // A request: the first round asks the provider, the object is in progress.
        var request = RestoreRequest.Create(Guid.NewGuid(), 1, blob.Id, bytes.Length, RestoreSpeed.Standard, 3, "AwsS3", null, null, "ana", null, _clock.GetUtcNow());
        await using (var db = _database.For("acme"))
        {
            db.RestoreRequests.Add(request);
            await db.SaveChangesAsync(Ct);
        }
        await RunRestoresAsync();
        (await RestoreAsync(request.Id)).Status.ShouldBe(RestoreStatus.InProgress);

        // Four hours later (and past the poll interval) the copy is there: ready for 3 days, told once.
        _clock.Advance(TimeSpan.FromHours(5));
        await RunRestoresAsync();
        var ready = await RestoreAsync(request.Id);
        ready.Status.ShouldBe(RestoreStatus.Ready);
        ready.IsReadable(_clock.GetUtcNow()).ShouldBeTrue();
        ready.NotifiedAt.ShouldNotBeNull();

        // While the copy lasts the file can move back to Hot, with its bytes intact.
        (await MoveAsync(blob.Id, StorageTier.Hot)).ShouldBe(1);
        var back = await BlobAsync(blob.Id);
        (back.Tier, back.RestoreRequired, back.Location).ShouldBe((StorageTier.Hot, false, Hot));
        (await ReadAsync(Hot, blob.Id)).ShouldBe(bytes);

        // The restore ends when its days are over.
        _clock.Advance(TimeSpan.FromDays(4));
        await RunRestoresAsync();
        (await RestoreAsync(request.Id)).Status.ShouldBe(RestoreStatus.Expired);
    }

    [Fact]
    public async Task AFileInArchivedStateDoesNotMoveUntilItIsRestored()
    {
        _minio.Require();
        var blob = await WriteHotAsync(new byte[1000]);
        await MoveAsync(blob.Id, StorageTier.Deep);

        (await MoveAsync(blob.Id, StorageTier.Hot)).ShouldBe(0);

        (await BlobAsync(blob.Id)).Tier.ShouldBe(StorageTier.Deep);
        await _stores!.Get((await BlobAsync(blob.Id)).Location!).RequestRestoreAsync(blob.Id, 2, RestoreSpeed.Bulk, Ct);
        _clock.Advance(TimeSpan.FromHours(5));
        (await MoveAsync(blob.Id, StorageTier.Hot)).ShouldBe(1);
    }

    [Fact]
    public async Task MinioReadsEveryObjectAtOnceSoItNeedsNoRestore()
    {
        _minio.Require();
        var blob = await WriteHotAsync(new byte[500]);
        var real = _real!.Get(Hot); // the real S3 store, not the simulation

        (await real.GetRestoreAsync(blob.Id, Ct)).State.ShouldBe(ObjectRestoreState.NotArchived);
        await real.RequestRestoreAsync(blob.Id, 3, RestoreSpeed.Standard, Ct); // not an error: nothing to restore
        (await real.GetRestoreAsync($"t/acme/2026/12/{Guid.NewGuid():N}", Ct)).State.ShouldBe(ObjectRestoreState.Missing);
    }

    /// <summary>Which connection of the real stores is "GLACIER": its objects are archived until a restore the clock has run through.</summary>
    private sealed class SimulatedGlacier(BlobStores inner, TimeProvider clock, TimeSpan restoreTakes) : IBlobStores
    {
        private readonly Dictionary<string, ArchivedStore> _stores = [];

        public IBlobStore Get(string location)
        {
            var real = inner.Get(location);
            if (!location.StartsWith("glacier|", StringComparison.Ordinal)) return real;
            lock (_stores) return _stores.TryGetValue(location, out var s) ? s : _stores[location] = new ArchivedStore(real, clock, restoreTakes);
        }

        public string ProviderOf(string connection) => connection == "glacier" ? "AwsS3" : inner.ProviderOf(connection, null);
        public string? StorageClassOf(string connection) => connection == "glacier" ? "GLACIER" : inner.StorageClassOf(connection, null);
        public ConnectionOrigin OriginOf(string connection) => inner.OriginOf(connection, null);
    }

    private sealed class ArchivedStore(IBlobStore real, TimeProvider clock, TimeSpan takes) : IBlobStore
    {
        private readonly Dictionary<string, (DateTimeOffset ReadyAt, DateTimeOffset Until)> _restores = [];

        public int MinPartSize => real.MinPartSize;
        public Task<string?> StartUploadAsync(string key, string contentType, CancellationToken ct) => real.StartUploadAsync(key, contentType, ct);
        public Task<string?> WritePartAsync(string key, string? uploadId, int partNumber, long offset, Stream data, long length, CancellationToken ct) =>
            real.WritePartAsync(key, uploadId, partNumber, offset, data, length, ct);
        public Task CompleteUploadAsync(string key, string? uploadId, IReadOnlyList<string> receipts, long size, CancellationToken ct) =>
            real.CompleteUploadAsync(key, uploadId, receipts, size, ct);
        public Task AbortUploadAsync(string key, string? uploadId, CancellationToken ct) => real.AbortUploadAsync(key, uploadId, ct);
        public Task<Uri?> GetDownloadUrlAsync(string key, string fileName, string contentType, bool inline, TimeSpan lifetime, CancellationToken ct) =>
            Task.FromResult<Uri?>(null);
        public Task DeleteAsync(string key, CancellationToken ct) => real.DeleteAsync(key, ct);

        public Task<BlobContent?> OpenAsync(string key, CancellationToken ct) =>
            Readable(key) ? real.OpenAsync(key, ct) : throw new InvalidOperationException("InvalidObjectState: the object is archived (GLACIER) and not restored.");

        public Task RequestRestoreAsync(string key, int days, RestoreSpeed speed, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            _restores.TryAdd(key, (now + takes, now + takes + TimeSpan.FromDays(days)));
            return Task.CompletedTask;
        }

        public async Task<ObjectRestore> GetRestoreAsync(string key, CancellationToken ct)
        {
            if ((await real.GetRestoreAsync(key, ct)).State == ObjectRestoreState.Missing) return new ObjectRestore(ObjectRestoreState.Missing, null);
            var now = clock.GetUtcNow();
            if (!_restores.TryGetValue(key, out var r)) return new ObjectRestore(ObjectRestoreState.Archived, null);
            if (now >= r.Until) { _restores.Remove(key); return new ObjectRestore(ObjectRestoreState.Archived, null); }
            return now >= r.ReadyAt ? new ObjectRestore(ObjectRestoreState.Restored, r.Until) : new ObjectRestore(ObjectRestoreState.InProgress, null);
        }

        private bool Readable(string key) => _restores.TryGetValue(key, out var r) && clock.GetUtcNow() >= r.ReadyAt && clock.GetUtcNow() < r.Until;
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
