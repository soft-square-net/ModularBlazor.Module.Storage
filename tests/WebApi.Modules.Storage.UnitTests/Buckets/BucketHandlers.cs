using Mediator;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Buckets;

public sealed class BucketHandlers
{
    private readonly HandlerFixture _f = new(me: "root");
    private readonly IBucketAdmin _admin = Substitute.For<IBucketAdmin>();
    private readonly IPlacementCensus _census = Substitute.For<IPlacementCensus>();
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly StorageOptions _options = new();
    private readonly List<object> _added = [];
    private static CancellationToken Ct => HandlerFixture.Ct;

    public BucketHandlers()
    {
        _admin.Connections().Returns(
        [
            new ConnectionDto("local", "Disk", null, null, null, false, null, false, false, null, "/data"),
            new ConnectionDto("minio", "S3", "http://minio:9000", null, null, true, "••••user", true, false, null, null),
            new ConnectionDto("files", "Folder", null, null, null, false, null, false, false, null, "/files")
        ]);
        _admin.ConnectionsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(_admin.Connections()));
        _census.AllAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new PlacementUse("default", "minio", "storage"),
            new PlacementUse("tenant acme", "minio", "acme-files"),
            new PlacementUse("tenant acme (cool tier)", "minio", "cool")
        ]);
        _f.Store.When(s => s.Add(Arg.Any<object>())).Do(call => _added.Add(call.Arg<object>()));
        _sender.Send(Arg.Any<GetPlacementQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<PlacementDto>>(new PlacementDto("acme", "minio", "S3", null, null, null, 0, 0, [], null)));
    }

    private BucketAudit Audit => new(_f.Scopes, NullLoggerFactory.Instance);

    private SetPlacementHandler SetPlacement() =>
        new(_f.Store, _admin, _f.Tenant, Options.Create(_options), Audit, _f.Clock, _sender);

    [Fact]
    public async Task ConnectionsSayWhichPlacementsUseThem()
    {
        var list = (await new ListConnectionsHandler(_admin, _census).Handle(new ListConnectionsQuery(), Ct)).Value;
        list.Single(c => c.Name == "minio").UsedBy.ShouldBe(["default", "tenant acme", "tenant acme (cool tier)"]);
        list.Single(c => c.Name == "files").UsedBy.ShouldBeEmpty();
    }

    [Fact]
    public async Task BucketsSayWhichPlacementsUseThem()
    {
        _admin.ListAsync("minio", Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<(string, DateTimeOffset?)>>.Success([("storage", null), ("acme-files", null), ("spare", null)]));
        var list = (await new ListBucketsHandler(_admin, _census).Handle(new ListBucketsQuery("minio"), Ct)).Value;
        list.Select(b => b.Name).ShouldBe(["acme-files", "spare", "storage"]);
        list.Single(b => b.Name == "acme-files").UsedBy.ShouldBe(["tenant acme"]);
        list.Single(b => b.Name == "spare").UsedBy.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABucketInUseIsNotDeleted()
    {
        var refused = await new DeleteBucketHandler(_admin, _census, Audit).Handle(new DeleteBucketCommand("minio", "cool"), Ct);
        refused.Status.ShouldBe(ResultStatus.Conflict);
        refused.Errors.Single().ShouldContain("tenant acme (cool tier)");
        await _admin.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default!, Ct);

        _admin.DeleteAsync("minio", "spare", Arg.Any<CancellationToken>()).Returns(Result.Success());
        (await new DeleteBucketHandler(_admin, _census, Audit).Handle(new DeleteBucketCommand("minio", "spare"), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ABadBucketNameIsRefused()
    {
        var refused = await new CreateBucketHandler(_admin, Audit).Handle(new CreateBucketCommand("minio", "Has_Caps"), Ct);
        refused.Status.ShouldBe(ResultStatus.Invalid);
        await _admin.DidNotReceiveWithAnyArgs().CreateAsync(default!, default!, default);
    }

    [Fact]
    public async Task PublicReadNeedsTheBucketsNameTyped()
    {
        var handler = new SetBucketAccessHandler(_admin, Audit);
        (await handler.Handle(new SetBucketAccessCommand("minio", "news", BucketAccess.PublicRead, null), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await handler.Handle(new SetBucketAccessCommand("minio", "news", BucketAccess.PublicRead, "new"), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await handler.Handle(new SetBucketAccessCommand("minio", "news", BucketAccess.Custom, "news"), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        await _admin.DidNotReceiveWithAnyArgs().SetPublicReadAsync(default!, default!, default, default);

        _admin.SetPublicReadAsync("minio", "news", true, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _admin.GetAccessAsync("minio", "news", Arg.Any<CancellationToken>())
            .Returns(Result<BucketAccessDto>.Success(new BucketAccessDto("minio", "news", BucketAccess.PublicRead, true, "{}", true, [])));
        (await handler.Handle(new SetBucketAccessCommand("minio", "news", BucketAccess.PublicRead, "news"), Ct)).Value.Access.ShouldBe(BucketAccess.PublicRead);

        // Private needs no confirmation.
        _admin.SetPublicReadAsync("minio", "news", false, Arg.Any<CancellationToken>()).Returns(Result.Success());
        (await handler.Handle(new SetBucketAccessCommand("minio", "news", BucketAccess.Private, null), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task CorsOriginsMustBeOrigins()
    {
        var handler = new SetBucketCorsHandler(_admin, Audit);
        (await handler.Handle(new SetBucketCorsCommand("minio", "news", ["https://example.com/path"]), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await handler.Handle(new SetBucketCorsCommand("minio", "news", ["ftp://example.com"]), Ct)).Status.ShouldBe(ResultStatus.Invalid);

        _admin.SetCorsAsync("minio", "news", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _admin.GetAccessAsync("minio", "news", Arg.Any<CancellationToken>())
            .Returns(Result<BucketAccessDto>.Success(new BucketAccessDto("minio", "news", BucketAccess.Private, false, null, true, ["https://a.example"])));
        (await handler.Handle(new SetBucketCorsCommand("minio", "news", [" https://a.example/ ", "https://A.example", ""]), Ct)).IsSuccess.ShouldBeTrue();
        await _admin.Received().SetCorsAsync("minio", "news", Arg.Is<IReadOnlyList<string>>(o => o.SequenceEqual(new[] { "https://a.example" })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APlacementNeedsAKnownConnectionAndAnExistingBucket()
    {
        (await SetPlacement().Handle(new SetPlacementCommand("nope", "x", null, null), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await SetPlacement().Handle(new SetPlacementCommand("minio", null, null, null), Ct)).Status.ShouldBe(ResultStatus.Invalid); // S3 needs a bucket
        (await SetPlacement().Handle(new SetPlacementCommand("local", "x", null, null), Ct)).Status.ShouldBe(ResultStatus.Invalid); // the disk has none

        _admin.ExistsAsync("minio", "missing", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        var missing = await SetPlacement().Handle(new SetPlacementCommand("minio", "missing", null, null), Ct);
        missing.Status.ShouldBe(ResultStatus.Invalid);
        missing.ValidationErrors.Single().ErrorMessage.ShouldContain("create it first");
        _added.ShouldBeEmpty();
    }

    [Fact]
    public async Task SettingAPlacementSavesItAndRecordsAnEvent()
    {
        _admin.ExistsAsync("minio", "acme-files", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        var result = await SetPlacement().Handle(new SetPlacementCommand("MINIO", "acme-files", "/acme/", 5_000), Ct);
        result.IsSuccess.ShouldBeTrue();

        var own = _added.OfType<PlacementSetting>().Single();
        (own.Connection, own.Bucket, own.Prefix, own.Quota, own.UpdatedBy).ShouldBe(("minio", "acme-files", "acme/", 5_000L, "root"));
        var change = _added.OfType<StorageEvent>().Single();
        change.Type.ShouldBe(StorageEventTypes.PlacementChanged);
        change.Detail.ShouldBe("(host settings) -> minio|acme-files|acme/ quota=5000");
        await _f.Store.Received(1).SaveAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ClearingEveryValueRemovesTheSetting()
    {
        var own = PlacementSetting.Create("root", _f.Clock.GetUtcNow());
        own.Set("local", null, null, null, "root", _f.Clock.GetUtcNow());
        _f.Store.PlacementSettingAsync(Arg.Any<CancellationToken>()).Returns(own);

        (await SetPlacement().Handle(new SetPlacementCommand(" ", null, "", null), Ct)).IsSuccess.ShouldBeTrue();
        _f.Store.Received().Remove(own);
        _added.OfType<StorageEvent>().Single().Detail.ShouldBe("local|*|* quota=* -> (host settings)");
    }

    [Fact]
    public async Task TheSameSettingTwiceChangesNothing()
    {
        var own = PlacementSetting.Create("root", _f.Clock.GetUtcNow());
        own.Set("local", null, null, 10, "root", _f.Clock.GetUtcNow());
        _f.Store.PlacementSettingAsync(Arg.Any<CancellationToken>()).Returns(own);

        (await SetPlacement().Handle(new SetPlacementCommand("local", null, null, 10), Ct)).IsSuccess.ShouldBeTrue();
        _added.ShouldBeEmpty();
        await _f.Store.DidNotReceive().SaveAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetPlacementShowsTheSettingOverTheHosts()
    {
        _options.Default.Connection = "minio";
        _options.Default.Bucket = "storage";
        _options.Default.Quota = 100;
        _f.Store.UsageAsync(Arg.Any<CancellationToken>()).Returns((40L, 2L));
        var handler = new GetPlacementHandler(_f.Store, _f.Tenant, Options.Create(_options), _admin);

        var host = (await handler.Handle(new GetPlacementQuery(), Ct)).Value;
        (host.TenantId, host.Connection, host.ConnectionKind, host.Bucket, host.Quota, host.Used, host.Pending, host.Own)
            .ShouldBe(("acme", "minio", "S3", "storage", 100L, 40L, 2L, (OwnPlacementDto?)null));

        var own = PlacementSetting.Create("root", _f.Clock.GetUtcNow());
        own.Set("files", "acme", null, 0, "root", _f.Clock.GetUtcNow());
        _f.Store.PlacementSettingAsync(Arg.Any<CancellationToken>()).Returns(own);
        var mine = (await handler.Handle(new GetPlacementQuery(), Ct)).Value;
        (mine.Connection, mine.ConnectionKind, mine.Bucket, mine.Quota).ShouldBe(("files", "Folder", "acme", (long?)null)); // 0: no limit
        mine.Own!.UpdatedBy.ShouldBe("root");
    }
}

public sealed class PlacementRules
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);

    private static PlacementSetting Own(string? connection, string? bucket, string? prefix, long? quota)
    {
        var own = PlacementSetting.Create("root", Now);
        own.Set(connection, bucket, prefix, quota, "root", Now);
        return own;
    }

    private static BlobPlacement Host => new()
    {
        Connection = "minio", Bucket = "storage", Prefix = "shared/", Quota = 100, KeepVersions = 5,
        Cool = new TierPlacement { Connection = "minio", Bucket = "cool" }
    };

    [Fact]
    public void NoSettingIsTheHostsPlacement() => StoragePlacements.Merge(Host, null).Bucket.ShouldBe("storage");

    [Fact]
    public void AnotherConnectionBringsItsOwnBucketAndPrefix()
    {
        var merged = StoragePlacements.Merge(Host, Own("files", null, null, null));
        (merged.Connection, merged.Bucket, merged.Prefix, merged.Quota).ShouldBe(("files", (string?)null, (string?)null, (long?)100));
        merged.KeepVersions.ShouldBe(5);
        merged.Cool!.Bucket.ShouldBe("cool");
    }

    [Fact]
    public void TheSameConnectionKeepsWhatTheSettingLeavesOut()
    {
        var merged = StoragePlacements.Merge(Host, Own(null, "acme", null, 0));
        (merged.Connection, merged.Bucket, merged.Prefix, merged.Limit).ShouldBe(("minio", "acme", "shared/", (long?)null));
    }

    [Theory]
    [InlineData(" a\\b/ ", "a/b/")]
    [InlineData("/", null)]
    public void PrefixesAreNormalized(string prefix, string? expected) => Own("minio", "x", prefix, null).Prefix.ShouldBe(expected);

    [Theory]
    [InlineData("a/../b")]
    [InlineData("a//b")]
    [InlineData("a|b")]
    public void BadPrefixesAreRefused(string prefix) => Should.Throw<DomainException>(() => Own("minio", "x", prefix, null));

    [Fact]
    public void ANegativeQuotaIsRefused() => Should.Throw<DomainException>(() => Own(null, null, null, -1));

    [Theory]
    [InlineData("news", true)]
    [InlineData("acme.files-2026", true)]
    [InlineData("ab", false)]
    [InlineData("Caps", false)]
    [InlineData("-start", false)]
    [InlineData("a..b", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("xn--bucket", false)]
    public void BucketNames(string name, bool ok) => (soft.square.net.WebApi.Modules.Storage.UseCases.Buckets.BucketNames.Problem(name) is null).ShouldBe(ok);

    [Fact]
    public void CorsOriginsAreDeduplicatedAndChecked()
    {
        CorsOrigins.Normalize(["*", "http://localhost:5070/", "HTTP://localhost:5070"], out var problem).ShouldBe(["*", "http://localhost:5070"]);
        problem.ShouldBeNull();
        CorsOrigins.Normalize(["http://host/x"], out problem).ShouldBeEmpty();
        problem.ShouldNotBeNull();
    }
}
