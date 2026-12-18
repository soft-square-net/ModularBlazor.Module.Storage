using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Quotas;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>The quota tree on a real database: counters move by atomic updates, so parallel writes cannot pass a limit.</summary>
public sealed class QuotaTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"quota-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<StorageDbContext> _options;
    private readonly Guid _photo = Guid.NewGuid(), _sports = Guid.NewGuid(), _video = Guid.NewGuid();

    public QuotaTests()
    {
        var services = new ServiceCollection().AddSingleton<DomainEventDispatcher>().BuildServiceProvider();
        _options = new DbContextOptionsBuilder<StorageDbContext>().UseSqlite($"DataSource={_file};Pooling=False")
            .UseApplicationServiceProvider(services).Options;
        using var db = new StorageDbContext(_options, Tenant());
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_file); } catch (IOException) { }
    }

    private static ITenantContext Tenant()
    {
        var info = new TenantInfo("acme", "acme", TenantStatus.Active, [], "", "");
        var tenant = Substitute.For<ITenantContext>();
        tenant.Tenant.Returns(info);
        tenant.Required.Returns(info);
        return tenant;
    }

    /// <summary>What one request gets: its own context, store and ledger.</summary>
    private sealed class Request : IDisposable
    {
        public StorageDbContext Db { get; }
        public QuotaStore Quotas { get; }
        public StorageStore Store { get; }
        public QuotaLedger Ledger { get; }
        public QuotaReconciler Reconciler { get; }

        public Request(DbContextOptions<StorageDbContext> options, bool enforce, IUnitTree? tree = null)
        {
            Db = new StorageDbContext(options, Tenant());
            Quotas = new QuotaStore(Db, TimeProvider.System);
            Store = new StorageStore(Db);
            tree ??= new NoUnitTree();
            var settings = Options.Create(new StorageOptions { Quotas = { Enforce = enforce } });
            Ledger = new QuotaLedger(Store, Quotas, tree, Tenant(), settings, TimeProvider.System, NullLoggerFactory.Instance);
            Reconciler = new QuotaReconciler(Quotas, Ledger, tree, TimeProvider.System);
        }

        public void Dispose() => Db.Dispose();
    }

    private Request Open(bool enforce = true, IUnitTree? tree = null) => new(_options, enforce, tree);

    private async Task SetNodeAsync(Guid unit, string? parent, long? limit, QuotaMode mode = QuotaMode.Allocated, bool borrow = false)
    {
        using var r = Open();
        var node = QuotaNode.Create(QuotaKind.Unit, QuotaScopes.Unit(unit), unit.ToString("N")[..4], $"/{unit:N}", parent, "admin", Now);
        node.SetLimits(limit, mode, borrow, null, null, "admin", Now);
        r.Quotas.Add(node);
        await r.Quotas.SaveAsync(Ct);
    }

    private async Task<Dictionary<string, UsageCounter>> CountersAsync()
    {
        using var r = Open();
        return (await r.Quotas.CountersAsync(Ct)).ToDictionary(c => c.Scope);
    }

    [Fact]
    public async Task AnUploadIsReservedAlongTheWholeChainThenCommitted()
    {
        await SetNodeAsync(_photo, null, 60 * MB);
        await SetNodeAsync(_sports, QuotaScopes.Unit(_photo), 40 * MB);
        var point = new ChargePoint(_sports, "ana");

        using (var r = Open()) (await r.Ledger.ReserveAsync(point, 10 * MB, Ct)).IsSuccess.ShouldBeTrue();
        var reserved = await CountersAsync();
        foreach (var scope in new[] { QuotaScopes.Unit(_sports), QuotaScopes.Unit(_photo), QuotaScopes.Tenant, QuotaScopes.User("ana") })
            (reserved[scope].Pending, reserved[scope].Used).ShouldBe((10 * MB, 0L), scope);

        using (var r = Open()) await r.Ledger.CommitAsync(point, 10 * MB, Ct);
        var committed = await CountersAsync();
        (committed[QuotaScopes.Unit(_photo)].Pending, committed[QuotaScopes.Unit(_photo)].Used).ShouldBe((0L, 10 * MB));
        (committed[QuotaScopes.User("ana")].Used, committed[QuotaScopes.User("ana")].Files).ShouldBe((10 * MB, 1L));
    }

    [Fact]
    public async Task ACollectionNodeIsACapUnderTheTenantAndCountsItsFolder()
    {
        var collection = Guid.NewGuid(); // the collection folder's id: the folder is bound to the unit of its own id
        using (var r = Open())
        {
            var node = QuotaNode.Create(QuotaKind.Collection, QuotaScopes.Unit(collection), "daily", null, QuotaScopes.Tenant, "archive", Now);
            node.SetLimits(30 * MB, QuotaMode.Cap, false, null, null, "archive", Now);
            r.Quotas.Add(node);
            await r.Quotas.SaveAsync(Ct);
        }
        var point = new ChargePoint(collection, "archive");

        using (var r = Open()) (await r.Ledger.ChargeAsync(point, 20 * MB, 1, Ct)).IsSuccess.ShouldBeTrue();
        using (var r = Open()) (await r.Ledger.ChargeAsync(point, 11 * MB, 1, Ct)).IsSuccess.ShouldBeFalse();

        var counters = await CountersAsync();
        (counters[QuotaScopes.Unit(collection)].Used, counters[QuotaScopes.Unit(collection)].Files).ShouldBe((20 * MB, 1L));
        counters[QuotaScopes.Tenant].Used.ShouldBe(20 * MB);
        using (var r = Open()) (await r.Ledger.ChargeAsync(point, 10 * MB, 1, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ACancelledUploadGivesItsReservationBack()
    {
        await SetNodeAsync(_sports, null, 40 * MB);
        var point = new ChargePoint(_sports, "ana");
        using (var r = Open()) (await r.Ledger.ReserveAsync(point, 30 * MB, Ct)).IsSuccess.ShouldBeTrue();
        using (var r = Open()) await r.Ledger.ReleaseAsync(point, 30 * MB, Ct);

        var counters = await CountersAsync();
        counters[QuotaScopes.Unit(_sports)].Pending.ShouldBe(0);
        using (var r = Open()) (await r.Ledger.ReserveAsync(point, 40 * MB, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ARefusalNamesTheNodeThatIsFullAndLeavesNothingBehind()
    {
        await SetNodeAsync(_photo, null, 60 * MB);
        await SetNodeAsync(_sports, QuotaScopes.Unit(_photo), 40 * MB);
        var point = new ChargePoint(_sports, "ana");

        using var r = Open();
        var refused = await r.Ledger.ReserveAsync(point, 41 * MB, Ct);

        refused.IsSuccess.ShouldBeFalse();
        string.Join(" ", refused.Errors).ShouldNotBeNullOrEmpty();
        (await CountersAsync()).Values.ShouldAllBe(c => c.Pending == 0 && c.Used == 0);
    }

    [Fact]
    public async Task WithoutEnforcingTheCountersMoveButNothingIsRefused()
    {
        await SetNodeAsync(_sports, null, 10 * MB);
        var point = new ChargePoint(_sports, "ana");

        using (var r = Open(enforce: false)) (await r.Ledger.ReserveAsync(point, 50 * MB, Ct)).IsSuccess.ShouldBeTrue();

        (await CountersAsync())[QuotaScopes.Unit(_sports)].Pending.ShouldBe(50 * MB);
    }

    [Fact]
    public async Task APersonsLimitHoldsEvenWhenTheUnitHasRoom()
    {
        await SetNodeAsync(_sports, null, 100 * MB);
        using (var r = Open())
        {
            var user = QuotaNode.Create(QuotaKind.User, QuotaScopes.User("ana"), "Ana", null, null, "admin", Now);
            user.SetLimits(5 * MB, QuotaMode.Allocated, false, null, null, "admin", Now);
            r.Quotas.Add(user);
            await r.Quotas.SaveAsync(Ct);
        }
        using var req = Open();

        (await req.Ledger.ReserveAsync(new ChargePoint(_sports, "ana"), 6 * MB, Ct)).IsSuccess.ShouldBeFalse();
        (await req.Ledger.ReserveAsync(new ChargePoint(_sports, "omar"), 6 * MB, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task TheCallersBarCarriesANameOnlyWhenTheirLimitHasOne()
    {
        await SetNodeAsync(_sports, null, 100 * MB);
        using (var r = Open())
        {
            var user = QuotaNode.Create(QuotaKind.User, QuotaScopes.User("ana"), "Ana", null, null, "admin", Now);
            user.SetLimits(5 * MB, QuotaMode.Allocated, false, null, null, "admin", Now);
            r.Quotas.Add(user);
            await r.Quotas.SaveAsync(Ct);
        }
        using var req = Open();
        async Task<string> CallersBarAsync(string person) =>
            (await req.Ledger.BarsAsync(new ChargePoint(_sports, person), Ct)).Single(b => b.Kind == QuotaKind.User).Name;

        (await CallersBarAsync("ana")).ShouldBe("Ana");
        // No name of their own: the server sends none, so the client can say "You" in the reader's language.
        (await CallersBarAsync("omar")).ShouldBeEmpty();
    }

    [Fact]
    public async Task ParallelUploadsCannotPassTheLimit()
    {
        await SetNodeAsync(_sports, null, 100 * MB, QuotaMode.Cap);
        var point = new ChargePoint(_sports, "ana");

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(async _ =>
        {
            await Task.Yield();
            using var r = Open();
            return (await r.Ledger.ReserveAsync(point, 10 * MB, Ct)).IsSuccess;
        }));

        results.Count(ok => ok).ShouldBe(10);
        var counters = await CountersAsync();
        counters[QuotaScopes.Unit(_sports)].Pending.ShouldBe(100 * MB);
        counters[QuotaScopes.User("ana")].Pending.ShouldBe(100 * MB);
        counters[QuotaScopes.Tenant].Pending.ShouldBe(100 * MB);
    }

    [Fact]
    public async Task ABorrowerTakesTheParentsPoolButNotMore()
    {
        await SetNodeAsync(_photo, null, 50 * MB);
        await SetNodeAsync(_sports, QuotaScopes.Unit(_photo), 40 * MB, borrow: true);
        var point = new ChargePoint(_sports, "ana");

        using (var r = Open()) (await r.Ledger.ReserveAsync(point, 40 * MB, Ct)).IsSuccess.ShouldBeTrue();
        using (var r = Open()) (await r.Ledger.ReserveAsync(point, 10 * MB, Ct)).IsSuccess.ShouldBeTrue();   // the pool
        using (var r = Open()) (await r.Ledger.ReserveAsync(point, 1, Ct)).IsSuccess.ShouldBeFalse();        // nothing left in photo
    }

    // ---- reconcile ----

    private async Task SeedFileAsync(Guid? unit, string user, long size, bool deleted = false)
    {
        using var r = Open();
        var root = await r.Db.Items.FirstOrDefaultAsync(i => i.Role == FolderRole.Root, Ct) ?? Item.CreateTop("acme", FolderRole.Root, "Files", [], Now);
        if (r.Db.Entry(root).State == EntityState.Detached) r.Store.Add(root);
        var folder = Item.CreateFolder(root, $"f{Guid.NewGuid():N}"[..8], user, Now);
        if (unit is { } id) folder.BindUnit(id, user, Now);
        var file = Item.CreateFile(folder, "a.bin", user, FileVersion.Create($"t/acme/{Guid.NewGuid():N}", size, null, user, Now), Now);
        if (deleted) file.Delete(user, Now);
        r.Store.Add(folder);
        r.Store.Add(file);
        await r.Store.SaveAsync(Ct);
    }

    [Fact]
    public async Task ReconcileReportsDriftWithoutChangingAnythingUntilToldTo()
    {
        await SetNodeAsync(_sports, null, 100 * MB);
        await SeedFileAsync(_sports, "ana", 7 * MB);
        await SeedFileAsync(_sports, "ana", 3 * MB, deleted: true); // still counted until purged (D16)
        using (var r = Open()) await r.Quotas.EnsureCountersAsync([QuotaScopes.Unit(_sports)], Ct); // counters at zero: they drifted

        using (var r = Open())
        {
            var report = await r.Reconciler.RunAsync(correct: false, "admin", Ct);
            report.Drifted.ShouldBeGreaterThan(0);
            report.Fixed.ShouldBeFalse();
            report.BytesCounted.ShouldBe(10 * MB);
        }
        (await CountersAsync())[QuotaScopes.Unit(_sports)].Used.ShouldBe(0);

        using (var r = Open())
        {
            var fixedRun = await r.Reconciler.RunAsync(correct: true, "admin", Ct);
            fixedRun.Fixed.ShouldBeTrue();
        }
        var counters = await CountersAsync();
        counters[QuotaScopes.Unit(_sports)].Used.ShouldBe(10 * MB);
        counters[QuotaScopes.User("ana")].Used.ShouldBe(10 * MB);
        counters[QuotaScopes.Tenant].Used.ShouldBe(10 * MB);

        using (var r = Open()) (await r.Reconciler.RunAsync(correct: false, "admin", Ct)).Drifted.ShouldBe(0);
    }

    [Fact]
    public async Task ReconcileCountsAFolderOfAHomeUnderItsOwnersPrimaryUnit()
    {
        await SetNodeAsync(_sports, null, 100 * MB);
        var tree = Substitute.For<IUnitTree>();
        tree.PrimaryUnitOfAsync("ana", Arg.Any<CancellationToken>()).Returns(_sports);
        tree.ListAsync(Arg.Any<CancellationToken>()).Returns([new UnitInfo(_sports, null, $"/{_sports:N}", "Sports")]);
        using (var r = Open())
        {
            var root = Item.CreateTop("acme", FolderRole.Root, "Files", [], Now);
            var homes = Item.CreateTop("acme", FolderRole.Homes, "Homes", [], Now);
            var home = Item.CreateHome(homes, "ana", Now);
            var file = Item.CreateFile(home, "a.bin", "ana", FileVersion.Create("t/acme/home", 4 * MB, null, "ana", Now), Now);
            r.Store.Add(root); r.Store.Add(homes); r.Store.Add(home); r.Store.Add(file);
            await r.Store.SaveAsync(Ct);
        }

        using (var r = Open(tree: tree)) await r.Reconciler.RunAsync(correct: true, "admin", Ct);

        (await CountersAsync())[QuotaScopes.Unit(_sports)].Used.ShouldBe(4 * MB);
    }

    // ---- the org tree ----

    [Fact]
    public async Task AUnitMovedInTheOrgTreeTakesItsUseToTheNewParents()
    {
        await SetNodeAsync(_photo, null, 100 * MB, QuotaMode.Cap);
        await SetNodeAsync(_video, null, 100 * MB, QuotaMode.Cap);
        await SetNodeAsync(_sports, QuotaScopes.Unit(_photo), 40 * MB, QuotaMode.Cap);
        var point = new ChargePoint(_sports, "ana");
        using (var r = Open()) { await r.Ledger.ReserveAsync(point, 10 * MB, Ct); await r.Ledger.CommitAsync(point, 10 * MB, Ct); }

        var tree = Substitute.For<IUnitTree>();
        tree.ListAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new UnitInfo(_photo, null, $"/{_photo:N}", "Photo"),
            new UnitInfo(_video, null, $"/{_video:N}", "Video"),
            new UnitInfo(_sports, _video, $"/{_video:N}/{_sports:N}", "Sports")
        ]);
        using (var r = Open(tree: tree))
        {
            var sync = new SyncQuotaUnitsHandler(r.Quotas, r.Ledger, null!, null!, TimeProvider.System);
            (await sync.ApplyAsync(Ct)).Value.ShouldBeGreaterThan(0);
        }

        var counters = await CountersAsync();
        counters[QuotaScopes.Unit(_photo)].Used.ShouldBe(0);
        counters[QuotaScopes.Unit(_video)].Used.ShouldBe(10 * MB);
        counters[QuotaScopes.Unit(_sports)].Used.ShouldBe(10 * MB);
        using var check = Open();
        (await check.Quotas.NodeAsync(QuotaScopes.Unit(_sports), Ct))!.ParentScope.ShouldBe(QuotaScopes.Unit(_video));
    }

    [Fact]
    public async Task AUnitRemovedFromTheOrgTreeLosesItsNodeAndItsFoldersGoUp()
    {
        await SetNodeAsync(_photo, null, 100 * MB, QuotaMode.Cap);
        await SetNodeAsync(_sports, QuotaScopes.Unit(_photo), 40 * MB, QuotaMode.Cap);
        await SeedFileAsync(_sports, "ana", MB);
        var tree = Substitute.For<IUnitTree>();
        tree.ListAsync(Arg.Any<CancellationToken>()).Returns([new UnitInfo(_photo, null, $"/{_photo:N}", "Photo")]);

        using (var r = Open(tree: tree)) await new SyncQuotaUnitsHandler(r.Quotas, r.Ledger, null!, null!, TimeProvider.System).ApplyAsync(Ct);

        using var check = Open();
        (await check.Quotas.NodeAsync(QuotaScopes.Unit(_sports), Ct)).ShouldBeNull();
        (await check.Quotas.FoldersBoundToAsync(_sports, Ct)).ShouldBeEmpty();
    }
}
