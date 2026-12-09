using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

internal sealed class JsonTickets : IExportTickets
{
    public string Protect(ExportTicketData data) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(data));

    public ExportTicketData? Unprotect(string ticket)
    {
        try { return JsonSerializer.Deserialize<ExportTicketData>(Convert.FromBase64String(ticket)); }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }
}

/// <summary>A tenant with no connections of its own.</summary>
internal sealed class NoOwnConnections : ITenantConnectionSource
{
    public string? TenantId => "acme";

    public TenantConnection? Find(string name) => null;

    public Task<TenantConnection?> FindAsync(string name, CancellationToken ct) => Task.FromResult<TenantConnection?>(null);

    public Task<IReadOnlyList<TenantConnection>> AllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TenantConnection>>([]);
}

internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>
/// The archive plumbing against real MinIO and a real database: importing a file by ticket (a server-side copy inside one connection,
/// a streamed copy between two, the ticket's link when the target cannot read the source connection), a changed byte caught on the way
/// in and by the fixity job, and what a ticket's link may point at.
/// </summary>
public sealed class ArchivePlumbingMinioTests : IClassFixture<MinioServer>, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private readonly MinioServer _minio;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "storage-a3-" + Guid.NewGuid().ToString("N"));
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly StorageDatabase _database = new();
    private readonly BlobStores? _stores;
    private readonly StorageOptions _options;
    private readonly JsonTickets _seal = new();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly IFileScanner _scanner = Substitute.For<IFileScanner>();
    private readonly IStorageWork _work = Substitute.For<IStorageWork>();
    private readonly ITicketFetcher _fetcher;
    private Guid _folderId;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string SourceBucket => $"a3-src-{_run}";
    private string TargetBucket => $"a3-dst-{_run}";
    private string SourceLocation => $"test|{SourceBucket}|";
    private string TargetLocation => $"test|{TargetBucket}|acme/";

    public ArchivePlumbingMinioTests(MinioServer minio)
    {
        _minio = minio;
        _options = new StorageOptions { Default = new BlobPlacement { Connection = "test", Bucket = TargetBucket, Prefix = "acme/" } };
        var acme = new TenantInfo("acme", "acme", TenantStatus.Active, [], "", "");
        _tenant.Required.Returns(acme);
        _scanner.Enabled.Returns(false);
        if (minio.Url is null) { _fetcher = Substitute.For<ITicketFetcher>(); return; }
        var connections = new BlobConnectionsOptions();
        foreach (var name in new[] { "test", "other" })
            connections.Connections[name] = new BlobConnectionOptions
            {
                ServiceUrl = minio.Url, AccessKey = minio.AccessKey, SecretKey = minio.SecretKey, ForcePathStyle = true, CreateBucket = true
            };
        _stores = new BlobStores(Options.Create(new LocalBlobOptions { Root = _root }), Options.Create(connections));
        _fetcher = new TicketFetcher(Options.Create(connections), Options.Create(_options), new NoOwnConnections());
    }

    public void Dispose()
    {
        _stores?.Dispose();
        _database.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private BlobStores Stores => _stores ?? throw new InvalidOperationException();

    private async Task SeedFolderAsync()
    {
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        var root = Item.CreateTop("acme", FolderRole.Root, "Files", [], Now);
        var folder = Item.CreateFolder(root, "Incoming", "ana", Now);
        store.Add(root);
        store.Add(folder);
        await store.SaveAsync(Ct);
        _folderId = folder.Id;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>A file of the source tenant "globex" on <paramref name="location"/>, and the ticket for it.</summary>
    private async Task<(byte[] Bytes, ExportTicketData Data)> SourceFileAsync(string location, int size, bool hostConnection = true, string? url = null,
        string? claimedHash = null, TimeSpan? lifetime = null)
    {
        var bytes = new byte[size];
        Random.Shared.NextBytes(bytes);
        var key = $"t/globex/2026/12/{Guid.NewGuid():N}";
        await BlobWrites.PutAsync(Stores.Get(location), key, "application/pdf", bytes, Ct);
        if (url is "presign") url = (await Stores.Get(location).GetDownloadUrlAsync(key, "report.pdf", "application/pdf", false, TimeSpan.FromMinutes(5), Ct))!.AbsoluteUri;
        var data = new ExportTicketData(Guid.NewGuid(), "globex", "acme", Guid.NewGuid(), 1, key, location, hostConnection, "report.pdf", "application/pdf", size,
            claimedHash ?? Sha(bytes), url, Now, Now + (lifetime ?? TimeSpan.FromMinutes(10)), "ana");
        return (bytes, data);
    }

    private async Task<ImportJob> QueueAsync(ExportTicketData data)
    {
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        var job = ImportJob.Start(data.Id, _seal.Protect(data), data.SourceTenant, data.ItemId, data.Version, data.FileName, data.ContentType, data.Size, data.Sha256,
            _folderId, NameConflict.KeepBoth, null, "ana", Now);
        store.Add(job);
        await store.SaveAsync(Ct);
        return job;
    }

    private async Task<int> RunAsync()
    {
        await using var db = _database.For("acme");
        return await new ImportRunner(new StorageStore(db), Stores, _seal, _fetcher, _scanner, _work, _tenant, Options.Create(_options), TimeProvider.System,
            NullLoggerFactory.Instance).RunAsync(Ct);
    }

    private async Task<ImportJob> ReloadAsync(Guid id)
    {
        await using var db = _database.For("acme");
        return await db.Set<ImportJob>().AsNoTracking().SingleAsync(j => j.Id == id, Ct);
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

    /// <summary>The blob and the file an import made, read back from the database.</summary>
    private async Task<(Blob Blob, Item File)> ImportedAsync(ImportJob job)
    {
        await using var db = _database.For("acme");
        var file = await db.Items.AsNoTracking().Include(i => i.Versions).SingleAsync(i => i.Id == job.ItemId, Ct);
        var blob = await db.Blobs.AsNoTracking().SingleAsync(b => b.Id == file.Versions.Single().BlobKey, Ct);
        return (blob, file);
    }

    [Fact]
    public async Task OneConnectionImportsByAServerSideCopy()
    {
        _minio.Require();
        await SeedFolderAsync();
        var (bytes, data) = await SourceFileAsync(SourceLocation, 1500);
        var job = await QueueAsync(data);

        (await RunAsync()).ShouldBe(1);

        var done = await ReloadAsync(job.Id);
        (done.Status, done.Mode, done.Ticket).ShouldBe((ImportStatus.Completed, ImportMode.ServerSideCopy, null));
        var (blob, file) = await ImportedAsync(done);
        file.Name.ShouldBe("report.pdf");
        blob.Sha256.ShouldBe(Sha(bytes)); // the hash comes with the file
        blob.Location.ShouldBe(TargetLocation);
        (await ReadAsync(TargetLocation, blob.Id)).ShouldBe(bytes);
        (await ReadAsync(SourceLocation, data.BlobKey)).ShouldBe(bytes); // the source keeps its copy
        await using var db = _database.For("acme");
        (await db.Set<StorageEvent>().Where(e => e.Type == StorageEventTypes.ImportFinished).SingleAsync(Ct)).Detail.ShouldStartWith("completed:");
    }

    [Fact]
    public async Task ALargeFileIsCopiedInPartsInsideTheProvider()
    {
        _minio.Require();
        await SeedFolderAsync();
        var (bytes, data) = await SourceFileAsync(SourceLocation, S3BlobStore.S3MinPartSize * 2 + 321);
        var (single, part) = (S3BlobStore.MaxSingleCopy, S3BlobStore.CopyPartSize);
        S3BlobStore.MaxSingleCopy = S3BlobStore.S3MinPartSize; // anything bigger takes the multipart copy
        S3BlobStore.CopyPartSize = S3BlobStore.S3MinPartSize;
        try
        {
            var job = await QueueAsync(data);
            (await RunAsync()).ShouldBe(1);

            var done = await ReloadAsync(job.Id);
            done.Mode.ShouldBe(ImportMode.ServerSideCopy);
            var (blob, _) = await ImportedAsync(done);
            (await ReadAsync(TargetLocation, blob.Id)).ShouldBe(bytes);
        }
        finally { (S3BlobStore.MaxSingleCopy, S3BlobStore.CopyPartSize) = (single, part); }
    }

    [Fact]
    public async Task TwoConnectionsImportByAStreamedCopy()
    {
        _minio.Require();
        await SeedFolderAsync();
        var (bytes, data) = await SourceFileAsync($"other|{SourceBucket}|", 8 * 1024 * 1024 + 1000); // two parts of the streamed copy
        var job = await QueueAsync(data);

        (await RunAsync()).ShouldBe(1);

        var done = await ReloadAsync(job.Id);
        (done.Status, done.Mode).ShouldBe((ImportStatus.Completed, ImportMode.Streamed));
        var (blob, _) = await ImportedAsync(done);
        (await ReadAsync(TargetLocation, blob.Id)).ShouldBe(bytes);
        blob.Sha256.ShouldBe(Sha(bytes));
    }

    [Fact]
    public async Task AConnectionOnlyTheSourceHasIsReadThroughTheTicketsLink()
    {
        _minio.Require();
        await SeedFolderAsync();
        // "theirs" is not a connection of this tenant: the bytes sit under a name only the source resolves, so the link is the way in.
        var (bytes, data) = await SourceFileAsync(SourceLocation, 2000, hostConnection: false, url: "presign");
        data = data with { Location = "theirs|somewhere|" };
        var job = await QueueAsync(data);

        (await RunAsync()).ShouldBe(1);

        var done = await ReloadAsync(job.Id);
        (done.Status, done.Mode).ShouldBe((ImportStatus.Completed, ImportMode.Link));
        var (blob, _) = await ImportedAsync(done);
        (await ReadAsync(TargetLocation, blob.Id)).ShouldBe(bytes);
    }

    [Fact]
    public async Task ALinkToAHostNobodyConfiguredIsRefusedAndNothingIsKept()
    {
        _minio.Require();
        await SeedFolderAsync();
        var (_, data) = await SourceFileAsync(SourceLocation, 100, hostConnection: false, url: "http://169.254.169.254/latest/meta-data/");
        data = data with { Location = "theirs|somewhere|" };
        var job = await QueueAsync(data);

        (await RunAsync()).ShouldBe(1);

        var done = await ReloadAsync(job.Id);
        done.Status.ShouldBe(ImportStatus.Failed);
        done.LastError!.ShouldContain("not one of the configured");
        await using var db = _database.For("acme");
        (await db.Items.CountAsync(i => i.Name == "report.pdf", Ct)).ShouldBe(0);
        (await db.Blobs.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task ABytesChangedInTransitIsCaughtByTheHashAndTheCopyIsRemoved()
    {
        _minio.Require();
        await SeedFolderAsync();
        var (bytes, data) = await SourceFileAsync(SourceLocation, 3000, claimedHash: Sha([1, 2, 3])); // the ticket promises other bytes
        var job = await QueueAsync(data);

        (await RunAsync()).ShouldBe(1);

        var done = await ReloadAsync(job.Id);
        done.Status.ShouldBe(ImportStatus.Failed);
        done.LastError!.ShouldContain("checksum");
        await using var db = _database.For("acme");
        (await db.Items.CountAsync(i => i.Name == "report.pdf", Ct)).ShouldBe(0); // no file appeared
        (await db.Blobs.CountAsync(Ct)).ShouldBe(0);
        (await db.Set<StorageEvent>().Where(e => e.Type == StorageEventTypes.ImportFinished).SingleAsync(Ct)).Detail.ShouldStartWith("failed:");
        (await ReadAsync(SourceLocation, data.BlobKey)).ShouldBe(bytes);
    }

    [Fact]
    public async Task ASizeThatDiffersFromTheTicketFailsTheImport()
    {
        _minio.Require();
        await SeedFolderAsync();
        var (_, data) = await SourceFileAsync(SourceLocation, 500);
        var job = await QueueAsync(data with { Size = 501 });

        await RunAsync();

        (await ReloadAsync(job.Id)).Status.ShouldBe(ImportStatus.Failed);
    }

    [Fact]
    public async Task ATicketIsOneImportEvenWhenTheJobIsQueuedTwice()
    {
        _minio.Require();
        await SeedFolderAsync();
        var (_, data) = await SourceFileAsync(SourceLocation, 100);
        await QueueAsync(data);

        await Should.ThrowAsync<DbUpdateException>(() => QueueAsync(data)); // the unique index on the ticket id: single use holds under a race
    }

    // --- fixity ---

    private async Task<(Blob Blob, byte[] Bytes)> WriteBlobAsync(string location, int size, bool hash = true, DateTimeOffset? checkedAt = null)
    {
        var bytes = new byte[size];
        Random.Shared.NextBytes(bytes);
        var blob = Blob.Create($"t/acme/2026/12/{Guid.NewGuid():N}", location, size, Now, sha256: hash ? Sha(bytes) : null);
        if (checkedAt is { } at) blob.FixityPassed(at);
        await BlobWrites.PutAsync(Stores.Get(location), blob.Id, "application/octet-stream", bytes, Ct);
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        store.Add(blob);
        await store.SaveAsync(Ct);
        return (blob, bytes);
    }

    private async Task<FixityRound> FixityAsync(DateTimeOffset at)
    {
        await using var db = _database.For("acme");
        return await new FixityJob(new StorageStore(db), Stores, new FixedTime(at), Options.Create(_options), NullLoggerFactory.Instance).RunAsync(Ct);
    }

    private async Task<Blob> BlobAsync(string key)
    {
        await using var db = _database.For("acme");
        return await db.Blobs.AsNoTracking().SingleAsync(b => b.Id == key, Ct);
    }

    [Fact]
    public async Task FixityGivesAHashToWhatHasNoneAndKeepsIt()
    {
        _minio.Require();
        var (blob, bytes) = await WriteBlobAsync(TargetLocation, 800, hash: false);

        var round = await FixityAsync(Now.AddDays(1));

        round.Hashed.ShouldBe(1);
        var read = await BlobAsync(blob.Id);
        (read.Sha256, read.FixityBroken).ShouldBe((Sha(bytes), false));
    }

    [Fact]
    public async Task FixityCatchesBytesThatChangedAndReportsItOnce()
    {
        _minio.Require();
        var (good, _) = await WriteBlobAsync(TargetLocation, 800, checkedAt: Now);
        var (bad, original) = await WriteBlobAsync(TargetLocation, 800, checkedAt: Now);
        var tampered = (byte[])original.Clone();
        tampered[10] ^= 0xFF; // one flipped bit pattern, the same length
        await BlobWrites.PutAsync(Stores.Get(TargetLocation), bad.Id, "application/octet-stream", tampered, Ct);

        var round = await FixityAsync(Now.AddDays(40)); // past the 30-day interval

        (round.Verified, round.Failed).ShouldBe((1, 1));
        (await BlobAsync(good.Id)).FixityBroken.ShouldBeFalse();
        var broken = await BlobAsync(bad.Id);
        broken.FixityBroken.ShouldBeTrue();
        broken.FixityError!.ShouldContain("checksum");
        broken.Sha256.ShouldBe(Sha(original)); // the truth is kept, not replaced by what is there now

        await FixityAsync(Now.AddDays(80)); // checked again: still broken, still one event
        await using var db = _database.For("acme");
        (await db.Set<StorageEvent>().CountAsync(e => e.Type == StorageEventTypes.FixityFailed, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task FixityReportsAMissingObject()
    {
        _minio.Require();
        var (blob, _) = await WriteBlobAsync(TargetLocation, 100, checkedAt: Now);
        await Stores.Get(TargetLocation).DeleteAsync(blob.Id, Ct);

        var round = await FixityAsync(Now.AddDays(40));

        round.Failed.ShouldBe(1);
        (await BlobAsync(blob.Id)).FixityError!.ShouldContain("missing");
    }

    [Fact]
    public async Task FixityLeavesRecentlyCheckedBlobsAlone()
    {
        _minio.Require();
        await WriteBlobAsync(TargetLocation, 100, checkedAt: Now);

        (await FixityAsync(Now.AddDays(1))).Total.ShouldBe(0);
    }
}
