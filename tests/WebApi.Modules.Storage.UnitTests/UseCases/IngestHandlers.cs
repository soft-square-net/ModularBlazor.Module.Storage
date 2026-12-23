using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Files;
using soft.square.net.WebApi.Modules.Storage.UseCases.Ingest;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>Another module hands over a picture: where it goes, what is refused, and that only its own files are deleted.</summary>
public class StorageFileIngestorTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];

    private readonly HandlerFixture _f = new();
    private readonly StorageOptions _options = new();
    private readonly IFileScanner _scanner = Substitute.For<IFileScanner>();

    public StorageFileIngestorTests()
    {
        _f.Blobs.MinPartSize.Returns(1);
        _f.Blobs.StartUploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        // EnsureAsync: find it, else make it (and keep it, as the real store does).
        _f.Store.EnsureAsync(Arg.Any<Func<CancellationToken, Task<Item?>>>(), Arg.Any<Func<Item>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            await call.Arg<Func<CancellationToken, Task<Item?>>>()(call.Arg<CancellationToken>()) ?? _f.Put(call.Arg<Func<Item>>()()));
        _f.Store.UsageAsync(Arg.Any<CancellationToken>()).Returns((0L, 0L));
        _f.Store.ItemsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => _f.Items.Where(i => call.Arg<IReadOnlyCollection<Guid>>().Contains(i.Id)).ToArray());
    }

    private StorageFileIngestor Ingestor => new(_f.Store, _f.Stores, _f.Tenant, _f.Clock, Options.Create(_options), _scanner,
        Substitute.For<IStorageWork>(), _f.Purger);

    private static FileIngestRequest Picture(byte[] bytes, string name = "front.jpg") =>
        new("realestate", name, "image/jpeg", new MemoryStream(bytes)) { Folder = "pictures" };

    [Fact]
    public async Task KeepsAPictureInAPublicOwnerFolderAndAnswersWithItsPublicPath()
    {
        var stored = await Ingestor.StoreAsync(Picture(Jpeg), Ct);

        stored.Length.ShouldBe(Jpeg.Length);
        stored.Sha256.ShouldBe(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Jpeg)));
        stored.Url.ShouldBe($"/api/storage/public/acme/{stored.AssetId}/front.jpg");
        var file = _f.Items.Single(i => !i.IsFolder);
        file.Id.ToString().ShouldBe(stored.AssetId);
        file.CreatedBy.ShouldBe("ingest:realestate");
        _f.Items.Single(i => i.IsFolder && i.Name == "realestate").IsPublic.ShouldBeTrue();
        _f.Items.Single(i => i.IsFolder && i.Name == StorageFileIngestor.RootFolderName).IsPublic.ShouldBeFalse();
        await _f.Blobs.Received(1).CompleteUploadAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>>(), Jpeg.Length, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefusesWhatIsNotAPictureWhateverTheStatedType()
    {
        var e = await Should.ThrowAsync<FileIngestRejectedException>(() => Ingestor.StoreAsync(Picture("<html>"u8.ToArray(), "x.jpg"), Ct));

        e.Message.ShouldContain("JPEG");
        _f.Items.Where(i => !i.IsFolder).ShouldBeEmpty();
    }

    [Fact]
    public async Task RefusesAnEmptyOrTooBigFileAndOverTheQuota()
    {
        await Should.ThrowAsync<FileIngestRejectedException>(() => Ingestor.StoreAsync(Picture([]), Ct));

        _options.IngestMaxBytes = 4;
        await Should.ThrowAsync<FileIngestRejectedException>(() => Ingestor.StoreAsync(Picture(Jpeg), Ct));

        _options.IngestMaxBytes = 1024;
        _options.Default = new BlobPlacement { Quota = 100 };
        _f.Store.UsageAsync(Arg.Any<CancellationToken>()).Returns((95L, 0L));
        (await Should.ThrowAsync<FileIngestRejectedException>(() => Ingestor.StoreAsync(Picture(Jpeg), Ct))).Message.ShouldNotBeEmpty();
        _f.Items.Where(i => !i.IsFolder).ShouldBeEmpty();
    }

    [Fact]
    public async Task SniffsTheFourPictureTypes()
    {
        StorageFileIngestor.Sniff(Jpeg).ShouldBe("image/jpeg");
        StorageFileIngestor.Sniff([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]).ShouldBe("image/png");
        StorageFileIngestor.Sniff("RIFF\0\0\0\0WEBPVP8 "u8).ShouldBe("image/webp");
        StorageFileIngestor.Sniff("\0\0\0\u0018ftypavif"u8).ShouldBe("image/avif");
        StorageFileIngestor.Sniff("GIF89a......"u8).ShouldBeNull();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task DeletesOnlyAFileItMade()
    {
        var stored = await Ingestor.StoreAsync(Picture(Jpeg), Ct);
        var mine = _f.Items.Single(i => !i.IsFolder);
        var other = _f.Put(Item.CreateFile(_f.Items.First(i => i.IsFolder), "other.jpg", "ana",
            FileVersion.Create("k2", 1, "image/jpeg", "ana", Tree.Now), Tree.Now));

        await Ingestor.DeleteAsync(other.Id.ToString(), Ct);
        await Ingestor.DeleteAsync("not-a-guid", Ct);
        other.IsDeleted.ShouldBeFalse();

        await Ingestor.DeleteAsync(stored.AssetId, Ct);
        mine.IsDeleted.ShouldBeTrue();
    }
}
