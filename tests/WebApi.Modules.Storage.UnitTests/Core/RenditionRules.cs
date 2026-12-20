using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

/// <summary>Which sizes an image offers, where crops are cut, the version, readable names and keys.</summary>
public class RenditionRules
{
    private static CropRatio Crop(string name) => Renditions.Crops.Single(c => c.Name == name);

    [Fact]
    public void TheSocialCardIs1200By630()
    {
        Crop("1.91:1").HeightAt(1200).ShouldBe(630);
        Crop("16:9").HeightAt(1920).ShouldBe(1080);
        Crop("3:4").HeightAt(960).ShouldBe(1280);
    }

    [Fact]
    public void AnImageOffersOnlyWidthsItNeedsNoUpscalingFor()
    {
        // 1500 x 1000: the whole image up to 1280, 16:9 up to 1280 (1500 wide), 3:4 only up to 750 wide (1000 * 3/4).
        Renditions.Sizes(1500, 1000, null).ShouldBe(
            [(270, 180), (320, 213), (540, 360), (640, 427), (960, 640), (1080, 720), (1200, 800), (1280, 853)]);
        // 180, 360 and 720 px high are the widths 320, 640 and 1280: each listed once.
        Renditions.Sizes(1500, 1000, Crop("16:9")).Select(s => s.Width).ShouldBe([320, 640, 960, 1200, 1280]);
        Renditions.Sizes(1500, 1000, Crop("3:4")).ShouldBe([(135, 180), (270, 360), (320, 427), (540, 720), (640, 853)]);
        Renditions.Sizes(200, 100, null).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(640, 427, null)]      // the whole image, its own ratio
    [InlineData(640, 360, "16:9")]
    [InlineData(640, 480, "4:3")]
    [InlineData(640, 640, "1:1")]
    [InlineData(1200, 630, "1.91:1")]
    [InlineData(640, 853, "3:4")]
    [InlineData(960, 640, null)]      // 3:2 is this image's own ratio
    [InlineData(1280, 549, "21:9")]
    [InlineData(320, 569, "9:16")]
    [InlineData(540, 720, "3:4")]     // by its height
    public void ASizeNamesTheWholeImageOrACrop(int width, int height, string? crop)
    {
        var spec = Renditions.Resolve(1500, 1000, width, height, RenditionFormat.Webp).ShouldNotBeNull();
        spec.Crop?.Name.ShouldBe(crop);
        (spec.Width, spec.Height).ShouldBe((width, height));
    }

    [Theory]
    [InlineData(641, 360)]  // not an offered width
    [InlineData(640, 361)]  // no ratio has that height
    [InlineData(1920, 1080)] // wider than the image: no upscaling
    [InlineData(960, 1280)]  // a 3:4 crop wider than the image allows
    [InlineData(810, 1080)]  // taller than the image
    [InlineData(500, 500)]   // neither the width nor the height is offered
    public void OtherSizesAreNotOffered(int width, int height) =>
        Renditions.Resolve(1500, 1000, width, height, RenditionFormat.Webp).ShouldBeNull();

    [Fact]
    public void ACropIsCentredOnTheFocalPoint()
    {
        // 2000 x 1000 to 1:1: a 1000 x 1000 square, centred on x = 0.6 (1200 px).
        Renditions.CropRect(2000, 1000, Crop("1:1"), new FocalPoint(0.6, 0.5)).ShouldBe(new PixelRect(700, 0, 1000, 1000));
        // Near the edge it moves back inside the image.
        Renditions.CropRect(2000, 1000, Crop("1:1"), new FocalPoint(0.95, 0.1)).ShouldBe(new PixelRect(1000, 0, 1000, 1000));
        Renditions.CropRect(2000, 1000, Crop("1:1"), new FocalPoint(0, 0)).ShouldBe(new PixelRect(0, 0, 1000, 1000));
        // A tall crop of a wide image: full height, cut sideways; a wide crop of a tall image: full width, cut up and down.
        Renditions.CropRect(1000, 2000, Crop("16:9"), new FocalPoint(0.5, 0.25)).ShouldBe(new PixelRect(0, 219, 1000, 563));
        Renditions.CropRect(2000, 1000, null, new FocalPoint(0.9, 0.9)).ShouldBe(new PixelRect(0, 0, 2000, 1000));
    }

    [Fact]
    public void TheVersionChangesWithTheBytesAndTheFocalPointOnly()
    {
        var id = Guid.NewGuid();
        var v = Renditions.Version(id, "t/acme/2026/12/a", FocalPoint.Center);
        Renditions.IsVersion(v).ShouldBeTrue();
        Renditions.Version(id, "t/acme/2026/12/a", new FocalPoint(0.5, 0.5)).ShouldBe(v);
        Renditions.Version(id, "t/acme/2026/12/a", new FocalPoint(0.5004, 0.4996)).ShouldBe(v); // kept to 0.1 %
        Renditions.Version(id, "t/acme/2026/12/b", FocalPoint.Center).ShouldNotBe(v);
        Renditions.Version(id, "t/acme/2026/12/a", new FocalPoint(0.3, 0.5)).ShouldNotBe(v);
        Renditions.Version(Guid.NewGuid(), "t/acme/2026/12/a", FocalPoint.Center).ShouldNotBe(v); // a copy keeps its own
    }

    [Theory]
    [InlineData("Cairo Metro Line 4.JPG", "cairo-metro-line-4")]
    [InlineData("مترو القاهرة_الخط الرابع.png", "مترو-القاهرة-الخط-الرابع")]
    [InlineData("  --IMG__0042 (2).jpeg", "img-0042-2")]
    [InlineData("???.png", "image")]
    public void FileNamesBecomeReadableSlugs(string name, string slug)
    {
        Renditions.SlugOfFile(name).ShouldBe(slug);
        Renditions.IsSlug(slug).ShouldBeTrue();
    }

    [Theory]
    [InlineData("Cairo")]
    [InlineData("a--b")]
    [InlineData("-a")]
    [InlineData("a b")]
    [InlineData("")]
    public void OnlySlugsAreAcceptedInUrls(string name) => Renditions.IsSlug(name).ShouldBeFalse();

    [Fact]
    public void ARenditionIsKeptNextToItsBlob()
    {
        var spec = new RenditionSpec(640, 360, RenditionFormat.Jpeg, Crop("16:9"));
        Renditions.Key("t/acme/2026/12/0123456789abcdef0123456789abcdef", "0a1b2c3d4e5f", spec)
            .ShouldBe("t/acme/2026/12/0123456789abcdef0123456789abcdef.r0a1b2c3d4e5f.640x360.jpg");
    }

    [Fact]
    public void AFocalPointIsAFractionOfTheImage()
    {
        var file = File(Root(), "photo.jpg");
        var before = file.Version;

        file.SetFocalPoint(0.25049, 0.75, "ana", Now);

        (file.FocalX, file.FocalY).ShouldBe((0.25, 0.75));
        file.Version.ShouldBe(before + 1);
        file.SetFocalPoint(0.25, 0.75, "ana", Now);
        file.Version.ShouldBe(before + 1); // unchanged: not touched
        file.SetFocalPoint(null, null, "ana", Now);
        file.FocalX.ShouldBeNull();
        Should.Throw<DomainException>(() => file.SetFocalPoint(1.2, 0.5, "ana", Now));
        Should.Throw<DomainException>(() => file.SetFocalPoint(0.5, null, "ana", Now));
        Should.Throw<DomainException>(() => file.SetFocalPoint(double.NaN, 0.5, "ana", Now));
        Should.Throw<DomainException>(() => Folder(Root(), "Photos").SetFocalPoint(0.5, 0.5, "ana", Now));
    }
}
