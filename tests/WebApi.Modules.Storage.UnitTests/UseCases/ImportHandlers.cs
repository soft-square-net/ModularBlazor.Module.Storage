using System.Text.Json;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases.HandlerFixture;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;

/// <summary>A ticket seal for tests: JSON, reversible, no keys.</summary>
internal sealed class PlainTickets : IExportTickets
{
    public string Protect(ExportTicketData data) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(data));

    public ExportTicketData? Unprotect(string ticket)
    {
        try { return JsonSerializer.Deserialize<ExportTicketData>(Convert.FromBase64String(ticket)); }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }
}

/// <summary>Starting an import by ticket: expiry, single use, the tenant it is for, and what the link guard says.</summary>
public class ImportHandlers
{
    private static readonly string Hash = new('A', 64);
    private readonly HandlerFixture _f = new();
    private readonly PlainTickets _seal = new();
    private readonly ITicketFetcher _fetcher = Substitute.For<ITicketFetcher>();
    private readonly IStorageWork _work = Substitute.For<IStorageWork>();
    private readonly List<ImportJob> _jobs = [];
    private readonly Item _folder;
    private readonly StartImportHandler _handler;

    public ImportHandlers()
    {
        var root = _f.Put(Root(Allow(PrincipalKind.Everyone, null, StorageRights.Modify)));
        _folder = _f.Put(Folder(root, "Incoming"));
        _f.Scopes.HasPermissionAsync(StoragePermissions.Lifecycle, Arg.Any<CancellationToken>()).Returns(true);
        _f.Store.When(s => s.Add(Arg.Any<ImportJob>())).Do(call => _jobs.Add(call.Arg<ImportJob>()));
        _f.Store.ImportOfTicketAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => _jobs.FirstOrDefault(j => j.TicketId == call.Arg<Guid>()));
        _f.Stores.OriginOf(Arg.Any<string>()).Returns(ConnectionOrigin.Host);
        _handler = new StartImportHandler(_f.Store, _f.Access, _f.Caller, _f.Stores, _seal, _fetcher, _f.Tenant, Options.Create(new StorageOptions { Default = new BlobPlacement { Connection = "host", Bucket = "b", Prefix = "acme/" } }), _work);
    }

    private ExportTicketData Data(TimeSpan? lifetime = null, string? forTenant = null, string location = "host|b|", bool host = true, string? url = null) => new(
        Guid.NewGuid(), "globex", forTenant, Guid.NewGuid(), 1, "t/globex/2026/12/k", location, host, "report.pdf", "application/pdf", 1234, Hash, url,
        Now, Now + (lifetime ?? TimeSpan.FromMinutes(10)), "ana");

    private Task<Ardalis.Result.Result<ImportDto>> StartAsync(ExportTicketData data, NameConflict conflict = NameConflict.KeepBoth) =>
        _handler.Handle(new StartImportCommand(_seal.Protect(data), _folder.Id, null, conflict), Ct).AsTask();

    [Fact]
    public async Task ATicketMakesAPendingJobAndWakesTheProcessor()
    {
        var result = await StartAsync(Data());

        result.IsSuccess.ShouldBeTrue(string.Join(";", result.Errors));
        result.Value.Status.ShouldBe(ImportStatus.Pending);
        result.Value.FileName.ShouldBe("report.pdf");
        _jobs.Count.ShouldBe(1);
        _work.Received(1).Notify("acme");
    }

    [Fact]
    public async Task AnExpiredTicketIsRefused()
    {
        var result = await StartAsync(Data(lifetime: TimeSpan.FromSeconds(-1)));

        result.IsSuccess.ShouldBeFalse();
        result.Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
        result.ValidationErrors.Single().ErrorMessage.ShouldContain("expired");
        _jobs.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATicketMakesOneImportEver()
    {
        var data = Data();
        (await StartAsync(data)).IsSuccess.ShouldBeTrue();

        var again = await StartAsync(data);

        again.Status.ShouldBe(Ardalis.Result.ResultStatus.Conflict);
        _jobs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFailedImportStillUsesUpItsTicket()
    {
        var data = Data();
        await StartAsync(data);
        _jobs[0].Fail("the bytes did not match", Now);

        (await StartAsync(data)).Status.ShouldBe(Ardalis.Result.ResultStatus.Conflict);
    }

    [Fact]
    public async Task ATicketForAnotherTenantIsForbidden()
    {
        var result = await StartAsync(Data(forTenant: "initech"));

        result.Status.ShouldBe(Ardalis.Result.ResultStatus.Forbidden);
        _jobs.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATicketForThisTenantIsAccepted() => (await StartAsync(Data(forTenant: "ACME"))).IsSuccess.ShouldBeTrue();

    [Fact]
    public async Task AnAlteredTicketIsRefused()
    {
        var result = await _handler.Handle(new StartImportCommand("not-a-ticket", _folder.Id, null, NameConflict.Fail), Ct);

        result.Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
    }

    [Fact]
    public async Task ATicketWithoutAWayToTheBytesIsRefused()
    {
        _f.Stores.OriginOf("theirs").Returns(ConnectionOrigin.None);

        var result = await StartAsync(Data(location: "theirs|b|", host: false, url: null));

        result.Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
        _jobs.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALinkTheGuardRefusesMakesNoJob()
    {
        _f.Stores.OriginOf("theirs").Returns(ConnectionOrigin.None);
        _fetcher.CheckAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns("The link's host 'evil.test' is not one of the configured storage endpoints.");

        var result = await StartAsync(Data(location: "theirs|b|", host: false, url: "http://evil.test/b/k"));

        result.Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
        result.ValidationErrors.Single().ErrorMessage.ShouldContain("evil.test");
        _jobs.ShouldBeEmpty();
    }

    [Fact]
    public async Task AllowedLinkMakesALinkJob()
    {
        _f.Stores.OriginOf("theirs").Returns(ConnectionOrigin.None);
        _fetcher.CheckAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns((string?)null);

        (await StartAsync(Data(location: "theirs|b|", host: false, url: "http://minio:9000/b/k"))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ANameTakenIsAConflictWhenTheCallerSaysFail()
    {
        _f.Put(File(_folder, "report.pdf"));

        (await StartAsync(Data(), NameConflict.Fail)).Status.ShouldBe(Ardalis.Result.ResultStatus.Conflict);
        (await StartAsync(Data(), NameConflict.KeepBoth)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void ImportPlansPickTheCheapestWay()
    {
        var stores = Substitute.For<IBlobStores>();
        stores.OriginOf("host").Returns(ConnectionOrigin.Host);
        stores.OriginOf("other").Returns(ConnectionOrigin.Host);
        stores.OriginOf("mine").Returns(ConnectionOrigin.Tenant);

        ImportPlans.Plan(Data(location: "host|b|"), stores, "host|c|").Mode.ShouldBe(ImportMode.ServerSideCopy); // one connection: inside the provider
        ImportPlans.Plan(Data(location: "host|b|"), stores, "other|c|").Mode.ShouldBe(ImportMode.Streamed);
        ImportPlans.Plan(Data(location: "mine|b|", host: false, url: "http://x/y"), stores, "host|c|").Mode.ShouldBe(ImportMode.Link);
        ImportPlans.Plan(Data(location: "mine|b|", host: false), stores, "host|c|").Mode.ShouldBeNull();
        ImportPlans.Plan(Data(location: "", host: true), stores, "host|c|").Mode.ShouldBe(ImportMode.Streamed); // the module's disk
    }
}
