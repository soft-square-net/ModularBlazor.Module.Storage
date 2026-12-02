using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Processing;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>The ImageSharp renderer on real images, rendition keys in the stores, and the store's rendition records.</summary>
public sealed class RenditionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly Rgba32 Red = new(220, 20, 20), Blue = new(20, 20, 220);
    private readonly StorageDatabase _database = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _database.Dispose();

    /// <summary>2000 x 1000: the left half red, the right half blue.</summary>
    private static async Task<MemoryStream> TwoHalvesAsync(Action<Image>? change = null)
    {
        using var image = new Image<Rgba32>(2000, 1000, Red);
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++) rows.GetRowSpan(y)[1000..].Fill(Blue);
        });
        change?.Invoke(image);
        var png = new MemoryStream();
        await image.SaveAsync(png, new PngEncoder(), Ct);
        png.Position = 0;
        return png;
    }

    private static CropRatio Square => Renditions.Crops.Single(c => c.Name == "1:1");

    [Theory]
    [InlineData(0.2, 220)] // the point on the red half: a red square
    [InlineData(0.8, 20)]  // on the blue half: a blue one
    public async Task ACropShowsWhatIsAroundTheFocalPoint(double focalX, byte red)
    {
        await using var source = await TwoHalvesAsync();
        var spec = new RenditionSpec(320, 320, RenditionFormat.Webp, Square);

        var bytes = await new ImageSharpRenderer().RenderAsync(source, Renditions.CropRect(2000, 1000, Square, new FocalPoint(focalX, 0.5)), spec, Ct);

        bytes.ShouldNotBeNull();
        Image.DetectFormat(bytes).DefaultMimeType.ShouldBe("image/webp");
        using var square = Image.Load<Rgba32>(bytes);
        (square.Width, square.Height).ShouldBe((320, 320));
        ((int)square[160, 160].R).ShouldBeInRange(red - 15, red + 15);
    }

    [Fact]
    public async Task JpegHasExactlyTheAskedSizeAndNoMetadata()
    {
        await using var source = await TwoHalvesAsync(image =>
        {
            image.Metadata.ExifProfile = new ExifProfile();
            image.Metadata.ExifProfile.SetValue(ExifTag.Artist, "someone");
        });
        var spec = new RenditionSpec(640, 320, RenditionFormat.Jpeg, null);

        var bytes = await new ImageSharpRenderer().RenderAsync(source, new PixelRect(0, 0, 2000, 1000), spec, Ct);

        bytes.ShouldNotBeNull();
        Image.DetectFormat(bytes).ShouldBe(JpegFormat.Instance);
        using var picture = Image.Load(bytes);
        (picture.Width, picture.Height).ShouldBe((640, 320));
        (picture.Metadata.ExifProfile?.TryGetValue(ExifTag.Artist, out _) ?? false).ShouldBeFalse();
    }

    [Fact]
    public async Task TheSizeIsTheUprightOne()
    {
        // Stored 2000 x 1000, shown turned a quarter (EXIF orientation 6): 1000 x 2000.
        await using var source = await TwoHalvesAsync(image =>
        {
            image.Metadata.ExifProfile = new ExifProfile();
            image.Metadata.ExifProfile.SetValue(ExifTag.Orientation, (ushort)6);
        });

        var size = await new ImageSharpRenderer().MeasureAsync(source, Ct);

        size.ShouldNotBeNull();
        (size.Width, size.Height).ShouldBe((1000, 2000));
    }

    [Fact]
    public async Task WhatIsNotAnImageIsNeitherMeasuredNorRendered()
    {
        using var garbage = new MemoryStream("not an image"u8.ToArray());
        (await new ImageSharpRenderer().MeasureAsync(garbage, Ct)).ShouldBeNull();
        garbage.Position = 0;
        (await new ImageSharpRenderer().RenderAsync(garbage, new PixelRect(0, 0, 1, 1), new RenditionSpec(320, 320, RenditionFormat.Webp, null), Ct))
            .ShouldBeNull();
    }

    [Fact]
    public void TheStoresAcceptRenditionKeys()
    {
        const string Blob = "t/acme/2026/12/0123456789abcdef0123456789abcdef";
        BlobKeys.Require(Blob + ".r0a1b2c3d4e5f.640x360.webp");
        BlobKeys.Require(Blob + ".r0a1b2c3d4e5f.1200x630.jpg");
        Should.Throw<ArgumentException>(() => BlobKeys.Require(Blob + ".r0a1b2c3d4e5f.640x360.exe"));
        Should.Throw<ArgumentException>(() => BlobKeys.Require(Blob + ".rZZ.640x360.webp"));
        Should.Throw<ArgumentException>(() => BlobKeys.Require(Blob + ".r0a1b2c3d4e5f.640x360.webp/../x"));
    }

    [Fact]
    public async Task ARenditionIsRecordedOnceAndCheckedOldestFirst()
    {
        var item = Guid.NewGuid();
        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            (await store.TryAddRenditionAsync(Rendition.Create("t/acme/2026/12/a.r0a1b2c3d4e5f.640x360.webp", item, "0a1b2c3d4e5f", "", 10, Now.AddHours(-3)), Ct)).ShouldBeTrue();
            (await store.TryAddRenditionAsync(Rendition.Create("t/acme/2026/12/a.r0a1b2c3d4e5f.320x180.webp", item, "0a1b2c3d4e5f", "", 10, Now.AddHours(-2)), Ct)).ShouldBeTrue();
            (await store.TryAddRenditionAsync(Rendition.Create("t/acme/2026/12/a.r0a1b2c3d4e5f.960x540.webp", item, "0a1b2c3d4e5f", "", 10, Now), Ct)).ShouldBeTrue();
        }
        await using (var db = _database.For("acme"))
        {
            // Another request made the same one meanwhile.
            var store = new StorageStore(db);
            (await store.TryAddRenditionAsync(Rendition.Create("t/acme/2026/12/a.r0a1b2c3d4e5f.640x360.webp", item, "0a1b2c3d4e5f", "", 10, Now), Ct)).ShouldBeFalse();
            (await store.RenditionAsync("t/acme/2026/12/a.r0a1b2c3d4e5f.640x360.webp", Ct)).ShouldNotBeNull();
            (await store.RenditionsToCheckAsync(Now.AddHours(-1), 10, Ct)).Select(r => r.Id)
                .ShouldBe(["t/acme/2026/12/a.r0a1b2c3d4e5f.640x360.webp", "t/acme/2026/12/a.r0a1b2c3d4e5f.320x180.webp"]);
        }
        await using (var db = _database.For("globex"))
            (await new StorageStore(db).RenditionsToCheckAsync(Now.AddDays(1), 10, Ct)).ShouldBeEmpty(); // another tenant's
    }
}
