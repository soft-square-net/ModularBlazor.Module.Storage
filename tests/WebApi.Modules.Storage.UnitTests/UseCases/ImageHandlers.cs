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
    private readonly List<soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate.Hold> _holds = [];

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
        _f.Store.HoldsOfAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
            _holds.Where(h => call.Arg<IReadOnlyCollection<Guid>>().Contains(h.ItemId)).ToArray());
        _images = new ImageSources(_f.Store, _f.Stores, _renderer, Options.Create(new StorageOptions()));
    }

    private void Hold(Item file, int? version, bool legal = false) =>
        _holds.Add(soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate.Hold.Place(file.Id, version, "content", "post:42", null, legal, "svc", Now));

    /// <summary>A second version of the file (new bytes), now the current one.</summary>
    private void NewVersion(Item file)
    {
        var key = $"t/acme/2026/12/{Guid.NewGuid():N}";
        _blobs[key] = Blob.Create(key, "", 3, Now);
        file.AddVersion(FileVersion.Create(key, 3, "image/jpeg", "ana", Now), "ana", Now);
    }

    private Result<RenditionResult> Pinned(Item file, int fileVersion, int width, int height, string? version) =>
        new GetRenditionHandler(_f.Store, _f.Stores, _images, _renderer, _f.Clock, NullLoggerFactory.Instance)
            .Handle(new GetRenditionQuery(file.Id, width, height, RenditionFormat.Webp, version, fileVersion), Ct).AsTask().Result;

    private ImageInfo PublicInfo(Item file, int fileVersion) =>
        new GetPublicImageInfoHandler(_f.Store, _images, _f.Tenant).Handle(new GetPublicImageInfoQuery(file.Id, fileVersion), Ct).AsTask().Result.Value;

    [Fact]
    public void APinnedVersionKeepsItsPublicAddressAfterTheFileGetsANewOne()
    {
        var file = Image(_public);
        var first = file.Current!.BlobKey;
        Hold(file, 1);
        NewVersion(file);

        var info = PublicInfo(file, 1);

        info.FileVersion.ShouldBe(1);
        info.Path.ShouldBe($"/api/storage/public/acme/{file.Id}/v1");
        info.Version.ShouldBe(Renditions.Version(file.Id, first, FocalPoint.Center));
        var rendition = Pinned(file, 1, 640, 360, info.Version).Value;
        rendition.IsCurrent.ShouldBeTrue();
        _renditions.Keys.ShouldContain(k => k.StartsWith(first + ".r", StringComparison.Ordinal)); // cut from the pinned bytes
        // The current URL shows the new version.
        PublicInfo(file).FileVersion.ShouldBe(2);
        PublicInfo(file).Path.ShouldBe($"/api/storage/public/acme/{file.Id}");
    }

    [Fact]
    public void AVersionNobodyPinsIsNotPublicByNumber()
    {
        var file = Image(_public);
        NewVersion(file);

        var info = PublicInfo(file, 1);

        info.FileVersion.ShouldBe(2); // the current one, as a republish would show
        info.Path.ShouldBe($"/api/storage/public/acme/{file.Id}");
        var rendition = Pinned(file, 1, 640, 360, "000000000000").Value;
        rendition.IsCurrent.ShouldBeFalse();
        rendition.Unpinned.ShouldBeTrue();
        rendition.Version.ShouldBe(PublicInfo(file).Version);
    }

    [Fact]
    public void AWholeFileOrLegalHoldPublishesNoOldVersion()
    {
        var file = Image(_public);
        Hold(file, null);
        Hold(file, 1, legal: true);
        NewVersion(file);

        PublicInfo(file, 1).FileVersion.ShouldBe(2);
        Pinned(file, 1, 640, 360, null).Value.Unpinned.ShouldBeTrue();
    }

    [Fact]
    public void ReleasingThePinSendsItsUrlsToTheCurrentVersion()
    {
        var file = Image(_public);
        Hold(file, 1);
        NewVersion(file);
        var pinned = PublicInfo(file, 1).Version;
        Pinned(file, 1, 640, 360, pinned).Value.IsCurrent.ShouldBeTrue();

        _holds.Clear();

        var after = Pinned(file, 1, 640, 360, pinned).Value;
        after.Unpinned.ShouldBeTrue();
        after.Version.ShouldBe(PublicInfo(file).Version);
    }

    [Fact]
    public void SignedInTheOldVersionHasAPublicPathOnlyWhilePinned()
    {
        var file = Image(_public);
        NewVersion(file);
        var handler = new GetImageInfoHandler(_f.Access, _images, _f.Store, _f.Tenant);

        var unpinned = handler.Handle(new GetImageInfoQuery(file.Id, 1), Ct).AsTask().Result.Value;
        Hold(file, 1);
        var pinned = handler.Handle(new GetImageInfoQuery(file.Id, 1), Ct).AsTask().Result.Value;

        unpinned.FileVersion.ShouldBe(1);
        unpinned.Path.ShouldBeNull();
        pinned.Path.ShouldBe($"/api/storage/public/acme/{file.Id}/v1");
    }

    [Fact]
    public void TheSweepKeepsRenditionsOfAPinnedVersion()
    {
        var file = Image(_public);
        var first = file.Current!.BlobKey;
        Hold(file, 1);
        NewVersion(file);
        var pinned = Renditions.Version(file.Id, first, FocalPoint.Center);
        var kept = RenditionRow.Create(first + ".r" + pinned + ".640x360.webp", file.Id, pinned, "", 3, Now.AddDays(-1));
        _f.Store.RenditionsToCheckAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<RenditionRow> { kept });

        var deleted = new RenditionSweeper(_f.Store, _f.Stores, _f.Clock, NullLoggerFactory.Instance).SweepAsync(Ct).Result;

        deleted.ShouldBe(0);
        _f.Store.DidNotReceive().Remove(kept);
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
        info.Crops.Select(c => c.Name).ShouldBe(["original", "16:9", "4:3", "1:1", "1.91:1", "3:4", "3:2", "21:9", "9:16"]);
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
        new GetImageInfoHandler(_f.Access, _images, _f.Store, _f.Tenant).Handle(new GetImageInfoQuery(file.Id), Ct).AsTask().Result.Value.Path.ShouldBeNull();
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

    /// <summary>A caller whose access list gives nothing on the file (a writer reaching a lead image someone else uploaded).</summary>
    private static void NoAccess(Item file) => Set(file, false);

    private Result<soft.square.net.WebApi.Modules.Storage.UseCases.Items.DownloadLink> Link(Item file, int? version = null) =>
        new soft.square.net.WebApi.Modules.Storage.UseCases.Items.GetDownloadLinkHandler(_f.Access, _f.Store, _f.Stores, _f.Tickets, _f.Tenant, _f.Caller,
                Options.Create(new StorageOptions()))
            .Handle(new soft.square.net.WebApi.Modules.Storage.UseCases.Items.GetDownloadLinkQuery(file.Id, version, true), Ct).AsTask().Result;

    private Result<ImageInfo> Info(Item file, int? version = null) =>
        new GetImageInfoHandler(_f.Access, _images, _f.Store, _f.Tenant).Handle(new GetImageInfoQuery(file.Id, version), Ct).AsTask().Result;

    [Fact]
    public void AnyoneSignedInReadsAnImageInAPublicFolder()
    {
        var file = Image(_public);
        NoAccess(file);

        var info = Info(file);

        info.IsSuccess.ShouldBeTrue();
        info.Value.Path.ShouldBe($"/api/storage/public/acme/{file.Id}");
        Link(file).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void APublicFolderGivesNoOldVersionToThoseItsAccessListLeavesOut()
    {
        var file = Image(_public);
        NewVersion(file);
        NoAccess(file);

        Info(file, 1).Status.ShouldBe(ResultStatus.Forbidden);
        Link(file, 1).Status.ShouldBe(ResultStatus.Forbidden);
        Link(file, 2).IsSuccess.ShouldBeTrue(); // the current one, named
    }

    [Fact]
    public void APinnedVersionOfAPublicImageHasInfoForAnyoneSignedIn()
    {
        var file = Image(_public);
        Hold(file, 1);
        NewVersion(file);
        NoAccess(file);

        Info(file, 1).Value.Path.ShouldBe($"/api/storage/public/acme/{file.Id}/v1");
    }

    [Fact]
    public void APrivateImageStaysForbidden()
    {
        var file = Image(_private);
        NoAccess(file);

        Info(file).Status.ShouldBe(ResultStatus.Forbidden);
        Link(file).Status.ShouldBe(ResultStatus.Forbidden);
    }

    [Fact]
    public void APublicFolderIsNotListedForThoseItsAccessListLeavesOut()
    {
        Set(_public, false);

        new soft.square.net.WebApi.Modules.Storage.UseCases.Items.GetDownloadLinkHandler(_f.Access, _f.Store, _f.Stores, _f.Tickets, _f.Tenant, _f.Caller,
                Options.Create(new StorageOptions()))
            .Handle(new soft.square.net.WebApi.Modules.Storage.UseCases.Items.GetDownloadLinkQuery(_public.Id, null, false), Ct).AsTask().Result
            .Status.ShouldBe(ResultStatus.Forbidden);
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
