using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using RenditionRow = soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate.Rendition;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>Image info, the focal point, renditions made once and kept, redirects to the current version, and the sweep.</summary>
public class ImageHandlers
{
    private readonly HandlerFixture _f = new();
    private readonly IImageRenderer _renderer = Substitute.For<IImageRenderer>();
    private readonly ImageSources _images;
    private readonly Item _public;
    private readonly Item _private;
    private readonly Dictionary<string, Blob> _blobs = [];
    private readonly Dictionary<string, Rendition> _renditions = [];

    public ImageHandlers()
    {
        var root = _f.Put(Root(Allow(PrincipalKind.Everyone, null, StorageRights.FullControl)));
        _public = _f.Put(Folder(root, "Published"));
        _public.SetPublic(true, "ana", Now);
        _private = _f.Put(Folder(root, "Drafts"));
        _renderer.Formats.Returns([RenditionFormat.Webp, RenditionFormat.Jpeg]);
        _renderer.MeasureAsync(Arg.Any<Stream>(), Arg.Any<CancellationToken>()).Returns(new ImageSize(1500, 1000));
        _renderer.RenderAsync(Arg.Any<Stream>(), Arg.Any<PixelRect>(), Arg.Any<RenditionSpec>(), Arg.Any<CancellationToken>()).Returns([7, 7, 7]);
        _f.Blobs.OpenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => new BlobContent(new MemoryStream([1, 2, 3]), 3));
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<string>>().Where(_blobs.ContainsKey).Select(k => _blobs[k]).ToArray());
        _f.Store.RenditionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _renditions.GetValueOrDefault(call.Arg<string>()));
        _f.Store.TryAddRenditionAsync(Arg.Any<Rendition>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var r = call.Arg<Rendition>();
            return _renditions.TryAdd(r.Id, r);
        });
        _f.Store.ItemsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => _f.Items.Where(i => call.Arg<IReadOnlyCollection<Guid>>().Contains(i.Id)).ToArray());
        _images = new ImageSources(_f.Store, _f.Stores, _renderer, Options.Create(new StorageOptions()));
    }

    private Item Image(Item folder, string name = "Cairo Metro.jpg", string type = "image/jpeg")
    {
        var key = $"t/acme/2026/12/{Guid.NewGuid():N}";
        _blobs[key] = Blob.Create(key, "", 3, Now);
        return _f.Put(Item.CreateFile(folder, name, "ana", FileVersion.Create(key, 3, type, "ana", Now), Now));
    }

    private Result<RenditionResult> Rendition(Item file, int width, int height, string? version, RenditionFormat format = RenditionFormat.Webp) =>
        new GetRenditionHandler(_f.Store, _f.Stores, _images, _renderer, _f.Clock, NullLoggerFactory.Instance)
            .Handle(new GetRenditionQuery(file.Id, width, height, format, version), Ct).AsTask().Result;

    private ImageInfo PublicInfo(Item file) =>
        new GetPublicImageInfoHandler(_f.Store, _images, _f.Tenant).Handle(new GetPublicImageInfoQuery(file.Id), Ct).AsTask().Result.Value;

    [Fact]
    public void TheInfoListsSizesCropsAndTheVersion()
    {
        var file = Image(_public);

        var info = PublicInfo(file);

        (info.Width, info.Height).ShouldBe((1500, 1000));
        info.Slug.ShouldBe("cairo-metro");
        info.Path.ShouldBe($"/api/storage/public/acme/{file.Id}");
        info.Formats.ShouldBe(["webp", "jpg"]);
        info.Crops.Select(c => c.Name).ShouldBe(["original", "16:9", "4:3", "1:1", "1.91:1", "3:4"]);
        info.Crops.Single(c => c.Name == "1.91:1").Sizes.ShouldContain(new ImageSize(1200, 630));
        info.Version.ShouldBe(Renditions.Version(file.Id, file.Current!.BlobKey, FocalPoint.Center));
        info.HasFocalPoint.ShouldBeFalse();
        _blobs[file.Current.BlobKey].Width.ShouldBe(1500); // measured once, kept on the blob
    }

    [Fact]
    public void APrivateFileHasNoPublicInfoOrRenditions()
    {
        var file = Image(_private);

        new GetPublicImageInfoHandler(_f.Store, _images, _f.Tenant).Handle(new GetPublicImageInfoQuery(file.Id), Ct).AsTask().Result
            .Status.ShouldBe(ResultStatus.NotFound);
        Rendition(file, 640, 360, null).Status.ShouldBe(ResultStatus.NotFound);
        // Signed in, the editor still gets it, without a public path.
        new GetImageInfoHandler(_f.Access, _images, _f.Tenant).Handle(new GetImageInfoQuery(file.Id), Ct).AsTask().Result.Value.Path.ShouldBeNull();
    }

    [Fact]
    public void AnOldOrMissingVersionAnswersTheCurrentOne()
    {
        var file = Image(_public);
        var current = PublicInfo(file).Version;

        var missing = Rendition(file, 640, 360, null).Value;
        var old = Rendition(file, 640, 360, "000000000000").Value;

        missing.IsCurrent.ShouldBeFalse();
        missing.Version.ShouldBe(current);
        old.Version.ShouldBe(current);
        _renderer.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IImageRenderer.RenderAsync)).ShouldBe(0);
    }

    [Fact]
    public void ARenditionIsMadeOnceAroundTheFocalPointAndKept()
    {
        var file = Image(_public);
        file.SetFocalPoint(0.8, 0.5, "ana", Now);
        var version = PublicInfo(file).Version;

        var first = Rendition(file, 640, 640, version, RenditionFormat.Jpeg).Value;

        first.IsCurrent.ShouldBeTrue();
        first.ContentType.ShouldBe("image/jpeg");
        _renderer.Received(1).RenderAsync(Arg.Any<Stream>(), new PixelRect(500, 0, 1000, 1000),
            Arg.Is<RenditionSpec>(s => s.Width == 640 && s.Height == 640 && s.Crop!.Name == "1:1"), Arg.Any<CancellationToken>());
        var key = Renditions.Key(file.Current!.BlobKey, version, new RenditionSpec(640, 640, RenditionFormat.Jpeg, null));
        _f.Blobs.Received(1).StartUploadAsync(key, "image/jpeg", Arg.Any<CancellationToken>());
        _renditions.ShouldContainKey(key);

        var second = Rendition(file, 640, 640, version, RenditionFormat.Jpeg).Value;

        second.IsCurrent.ShouldBeTrue();
        _renderer.Received(1).RenderAsync(Arg.Any<Stream>(), Arg.Any<PixelRect>(), Arg.Any<RenditionSpec>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(640, 361, RenditionFormat.Webp)]  // no such crop
    [InlineData(1920, 1080, RenditionFormat.Webp)] // wider than the image
    [InlineData(640, 360, RenditionFormat.Avif)]   // not encoded here
    public void SizesAndFormatsNotOfferedAreNotFound(int width, int height, RenditionFormat format)
    {
        var file = Image(_public);
        Rendition(file, width, height, PublicInfo(file).Version, format).Status.ShouldBe(ResultStatus.NotFound);
    }

    [Fact]
    public void WhatIsNotAnImageHasNoRenditions()
    {
        var file = Image(_public, "notes.txt", "text/plain");
        Rendition(file, 640, 360, null).Status.ShouldBe(ResultStatus.NotFound);
    }

    [Fact]
    public void ANewFocalPointGivesANewVersion()
    {
        var file = Image(_public);
        var before = PublicInfo(file).Version;

        var info = new SetFocalPointHandler(_f.Access, _images, _f.Store, _f.Caller, _f.Tenant)
            .Handle(new SetFocalPointCommand(file.Id, 0.2, 0.3), Ct).AsTask().Result.Value;

        info.HasFocalPoint.ShouldBeTrue();
        (info.FocalX, info.FocalY).ShouldBe((0.2, 0.3));
        info.Version.ShouldNotBe(before);
        _f.Store.Received().SaveAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void SettingTheFocalPointNeedsWriteAttributes()
    {
        var file = Image(_public);
        Set(file, false, Allow(PrincipalKind.Everyone, null, StorageRights.Read));

        new SetFocalPointHandler(_f.Access, _images, _f.Store, _f.Caller, _f.Tenant)
            .Handle(new SetFocalPointCommand(file.Id, 0.2, 0.3), Ct).AsTask().Result.Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public void TheSweepDeletesRenditionsOfOldVersionsOnly()
    {
        var file = Image(_public);
        var gone = Image(_public);
        var current = Renditions.Version(file.Id, file.Current!.BlobKey, FocalPoint.Center);
        var live = RenditionRow.Create(file.Current.BlobKey + ".r" + current + ".640x360.webp", file.Id, current, "", 3, Now.AddDays(-1));
        var stale = RenditionRow.Create(file.Current.BlobKey + ".r000000000000.640x360.webp", file.Id, "000000000000", "", 3, Now.AddDays(-1));
        var orphan = RenditionRow.Create(gone.Current!.BlobKey + ".r111111111111.640x360.webp", Guid.NewGuid(), "111111111111", "", 3, Now.AddDays(-1));
        _f.Store.RenditionsToCheckAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<RenditionRow> { live, stale, orphan });

        var deleted = new RenditionSweeper(_f.Store, _f.Stores, _f.Clock, NullLoggerFactory.Instance).SweepAsync(Ct).Result;

        deleted.ShouldBe(2);
        _f.Blobs.Received(1).DeleteAsync(stale.Id, Arg.Any<CancellationToken>());
        _f.Blobs.Received(1).DeleteAsync(orphan.Id, Arg.Any<CancellationToken>());
        _f.Store.Received(1).Remove(stale);
        _f.Store.DidNotReceive().Remove(live);
        live.CheckedAt.ShouldBe(Now);
    }
}
