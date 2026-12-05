using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Events;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Withdrawals;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>MD3a: withdraw and reinstate, who may, the legal hold, and every route refusing a withdrawn version (410).</summary>
public class WithdrawalHandlers
{
    private readonly HandlerFixture _f = new();
    private readonly Item _public;
    private readonly List<Hold> _holds = [];
    private readonly Dictionary<string, Blob> _blobs = [];
    private readonly List<Rendition> _renditions = [];
    private readonly IStorageWork _work = Substitute.For<IStorageWork>();
    private readonly WithdrawnFiles _files;

    public WithdrawalHandlers()
    {
        var root = _f.Put(Root(Allow(PrincipalKind.Everyone, null, StorageRights.FullControl)));
        _public = _f.Put(Folder(root, "Published"));
        _public.SetPublic(true, "ana", Now);
        _f.Store.HoldsOfAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
            _holds.Where(h => call.Arg<IReadOnlyCollection<Guid>>().Contains(h.ItemId)).ToArray());
        _f.Store.HoldsByReferenceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            _holds.Where(h => h.Owner == call.ArgAt<string>(0) && h.Reference == call.ArgAt<string>(1)).ToArray());
        _f.Store.When(s => s.Add(Arg.Any<Hold>())).Do(call => _holds.Add(call.Arg<Hold>()));
        _f.Store.When(s => s.Remove(Arg.Any<Hold>())).Do(call => _holds.Remove(call.Arg<Hold>()));
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(call =>
            call.Arg<IReadOnlyCollection<string>>().Where(_blobs.ContainsKey).Select(k => _blobs[k]).ToArray());
        _f.Store.RenditionsOfAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            _renditions.Where(r => r.ItemId == call.Arg<Guid>()).ToArray());
        _f.Store.When(s => s.Remove(Arg.Any<Rendition>())).Do(call => _renditions.Remove(call.Arg<Rendition>()));
        _f.Store.FilesWithBlobAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            _f.Items.Where(i => !i.IsFolder && i.Versions.Any(v => v.BlobKey == call.Arg<string>())).ToArray());
        _f.Blobs.OpenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => new BlobContent(new MemoryStream([1, 2, 3]), 3));
        _f.Scopes.HasPermissionAsync(StoragePermissions.Withdraw, Arg.Any<CancellationToken>()).Returns(true);
        _files = new WithdrawnFiles(_f.Store, _f.Stores, _work, _f.Tenant, Options.Create(new StorageOptions()), NullLoggerFactory.Instance);
    }

    private Item Image(string name = "lead.jpg")
    {
        var key = $"t/acme/2026/12/{Guid.NewGuid():N}";
        var blob = Blob.Create(key, "", 3, Now, thumbnail: true);
        blob.ThumbnailMade(true);
        blob.Measured(1500, 1000);
        _blobs[key] = blob;
        return _f.Put(Item.CreateFile(_public, name, "ana", FileVersion.Create(key, 3, "image/jpeg", "ana", Now), Now));
    }

    private Result<WithdrawalDto> Withdraw(Item file, string reason = "rights", int? version = null, string? note = null) =>
        new WithdrawHandler(_f.Store, _f.Caller, _files).Handle(new WithdrawCommand(file.Id, version, reason, note), Ct).AsTask().Result;

    private Result<WithdrawalDto> Reinstate(Item file, int? version = null) =>
        new ReinstateHandler(_f.Store, _f.Caller, _files).Handle(new ReinstateCommand(file.Id, version), Ct).AsTask().Result;

    private IReadOnlyList<WithdrawalDto> History(Item file) =>
        new GetWithdrawalsHandler(_f.Store, _f.Access, _f.Caller).Handle(new GetWithdrawalsQuery(file.Id), Ct).AsTask().Result.Value;

    [Fact]
    public void WithdrawingNeedsTheWithdrawPermission()
    {
        var file = Image();
        _f.Scopes.HasPermissionAsync(StoragePermissions.Withdraw, Arg.Any<CancellationToken>()).Returns(false);

        Withdraw(file).Status.ShouldBe(ResultStatus.Forbidden);
        Reinstate(file).Status.ShouldBe(ResultStatus.Forbidden);
        file.Withdrawals.ShouldBeEmpty();
    }

    [Fact]
    public void AnUnknownReasonOrVersionIsRefused()
    {
        var file = Image();
        Withdraw(file, "boring").Status.ShouldBe(ResultStatus.Invalid);
        Withdraw(file, version: 9).Status.ShouldBe(ResultStatus.NotFound);
        Withdraw(file).IsSuccess.ShouldBeTrue();
        Withdraw(file).Status.ShouldBe(ResultStatus.Conflict); // already withdrawn
    }

    [Fact]
    public void ALegalWithdrawalHoldsTheBytesAndOnlyLegalHoldersReinstateItOrReadItsNote()
    {
        var file = Image();

        var withdrawn = Withdraw(file, "legal", note: "court order");

        withdrawn.Value.Reason.ShouldBe("legal");
        withdrawn.Value.Note.ShouldBeNull(); // the caller may not release legal holds
        var hold = _holds.Single();
        (hold.Owner, hold.Legal, hold.FileVersion).ShouldBe(("storage", true, (int?)null));
        Reinstate(file).Status.ShouldBe(ResultStatus.Forbidden);

        _f.Scopes.HasPermissionAsync(StoragePermissions.LegalHolds, Arg.Any<CancellationToken>()).Returns(true);
        History(file).Single().Note.ShouldBe("court order");
        var ended = Reinstate(file);
        ended.IsSuccess.ShouldBeTrue();
        ended.Value.ReinstatedAt.ShouldNotBeNull();
        _holds.ShouldBeEmpty();
        file.CurrentWithdrawal.ShouldBeNull();
    }

    [Fact]
    public void ARightsNoteIsShownToEveryoneWhoMayReadTheHistory()
    {
        var file = Image();
        Withdraw(file, "rights", note: "licence ended");
        _f.Scopes.HasPermissionAsync(StoragePermissions.Withdraw, Arg.Any<CancellationToken>()).Returns(false);

        History(file).Single().Note.ShouldBe("licence ended"); // read through the access list
    }

    [Fact]
    public void WithdrawingDeletesTheVersionsRenditionsAndThumbnailAndReinstatingAsksForTheThumbnailAgain()
    {
        var file = Image();
        var key = file.Current!.BlobKey;
        _renditions.Add(Rendition.Create($"{key}.r0a1b2c3d4e5f.640x360.webp", file.Id, "0a1b2c3d4e5f", "", 3, Now));
        _renditions.Add(Rendition.Create($"t/acme/other.r0a1b2c3d4e5f.640x360.webp", file.Id, "0a1b2c3d4e5f", "", 3, Now));

        Withdraw(file);

        _renditions.Select(r => r.Id).ShouldBe(["t/acme/other.r0a1b2c3d4e5f.640x360.webp"]);
        _blobs[key].Thumbnail.ShouldBe(ThumbnailState.None);
        _f.Blobs.Received().DeleteAsync($"{key}.r0a1b2c3d4e5f.640x360.webp", Arg.Any<CancellationToken>());
        _f.Blobs.Received().DeleteAsync(_blobs[key].ThumbnailKey, Arg.Any<CancellationToken>());

        Reinstate(file).IsSuccess.ShouldBeTrue();
        _blobs[key].Thumbnail.ShouldBe(ThumbnailState.Pending);
        _work.Received().Notify("acme");
    }

    [Fact]
    public void EveryServingPathAnswersGone()
    {
        var file = Image();
        Withdraw(file);

        Gone.Is(new GetFileContentHandler(_f.Access, _f.Store, _f.Stores).Handle(new GetFileContentQuery(file.Id, null), Ct).AsTask().Result).ShouldBeTrue();
        Gone.Is(new GetDownloadLinkHandler(_f.Access, _f.Store, _f.Stores, _f.Tickets, _f.Tenant, _f.Caller, Options.Create(new StorageOptions()))
            .Handle(new GetDownloadLinkQuery(file.Id, null, true), Ct).AsTask().Result).ShouldBeTrue();
        Gone.Is(new OpenPublicFileHandler(_f.Store, _f.Stores, _f.Tickets, _f.Tenant, _f.Clock, Options.Create(new StorageOptions()))
            .Handle(new OpenPublicFileQuery(file.Id), Ct).AsTask().Result).ShouldBeTrue();

        var renderer = Substitute.For<IImageRenderer>();
        renderer.Formats.Returns([RenditionFormat.Webp]);
        var images = new ImageSources(_f.Store, _f.Stores, renderer, Options.Create(new StorageOptions()));
        Gone.Is(new GetImageInfoHandler(_f.Access, images, _f.Store, _f.Tenant).Handle(new GetImageInfoQuery(file.Id), Ct).AsTask().Result).ShouldBeTrue();
        Gone.Is(new GetPublicImageInfoHandler(_f.Store, images, _f.Tenant).Handle(new GetPublicImageInfoQuery(file.Id), Ct).AsTask().Result).ShouldBeTrue();
        Gone.Is(new GetRenditionHandler(_f.Store, _f.Stores, images, renderer, _f.Clock, NullLoggerFactory.Instance)
            .Handle(new GetRenditionQuery(file.Id, 640, 360, RenditionFormat.Webp, "x"), Ct).AsTask().Result).ShouldBeTrue();
        // A pinned (version-addressed) URL of the withdrawn version is gone too, not redirected.
        Gone.Is(new GetRenditionHandler(_f.Store, _f.Stores, images, renderer, _f.Clock, NullLoggerFactory.Instance)
            .Handle(new GetRenditionQuery(file.Id, 640, 360, RenditionFormat.Webp, "x", 1), Ct).AsTask().Result).ShouldBeTrue();
        Gone.Is(new OpenPublicFileHandler(_f.Store, _f.Stores, _f.Tickets, _f.Tenant, _f.Clock, Options.Create(new StorageOptions()))
            .Handle(new OpenPublicFileQuery(file.Id, 1), Ct).AsTask().Result).ShouldBeTrue();
    }

    [Fact]
    public void AVersionWithdrawalLeavesTheCurrentVersionServed()
    {
        var file = Image();
        var key = $"t/acme/2026/12/{Guid.NewGuid():N}";
        _blobs[key] = Blob.Create(key, "", 3, Now);
        file.AddVersion(FileVersion.Create(key, 3, "image/jpeg", "ana", Now), "ana", Now);

        Withdraw(file, "editorial", version: 1);

        new GetFileContentHandler(_f.Access, _f.Store, _f.Stores).Handle(new GetFileContentQuery(file.Id, null), Ct).AsTask().Result.IsSuccess.ShouldBeTrue();
        Gone.Is(new GetFileContentHandler(_f.Access, _f.Store, _f.Stores).Handle(new GetFileContentQuery(file.Id, 1), Ct).AsTask().Result).ShouldBeTrue();
        ItemDto.From(file, StorageRights.FullControl).Withdrawn.ShouldBeNull();
    }

    [Fact]
    public void AWithdrawnFileIsNotCopiedAndShowsItsState()
    {
        var file = Image();
        Withdraw(file, "legal");

        var copied = new CopyItemsHandler(_f.Store, _f.Access, _f.Caller, Options.Create(new StorageOptions()))
            .Handle(new CopyItemsCommand([file.Id], _public.Id), Ct).AsTask().Result.Value;

        copied.Done.ShouldBeEmpty();
        copied.Failed.Single().Reason.ShouldBe(Gone.Message("lead.jpg"));
        ItemDto.From(file, StorageRights.FullControl).Withdrawn!.Reason.ShouldBe("legal");
    }

    [Fact]
    public void TheIntegrationEventsCarryTheContractData()
    {
        var events = Substitute.For<IIntegrationEvents>();
        var writer = new ItemEventWriter(_f.Store, events, _f.Tenant);
        var file = Image();
        ((IHasDomainEvents)file).TakeDomainEvents();
        file.Withdraw(null, WithdrawalReason.Rights, "x", "ana", Now);
        file.Reinstate(null, "ana", Now);

        foreach (var e in ((IHasDomainEvents)file).TakeDomainEvents().OfType<ItemEvent>()) writer.HandleAsync(e, Ct);

        events.Received().Publish(StorageIntegration.FileWithdrawn, new StorageFileWithdrawn("acme", file.Id, null, "rights", Now), $"item:{file.Id:D}");
        events.Received().Publish(StorageIntegration.FileReinstated, new StorageFileReinstated("acme", file.Id, null, Now), $"item:{file.Id:D}");
    }
}
