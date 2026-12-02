using System.Text.Json;
using Ardalis.Result;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;
using soft.square.net.WebApi.Modules.Storage.Web.Office;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>
/// The WOPI routes as the editor calls them, through a gateway that reaches the replica by an internal name: the
/// proof check (the URL the editor signed, the timestamp), the PascalCase CheckFileInfo, and the tokens.
/// </summary>
public sealed class WopiRoutes : IAsyncDisposable
{
    private const string Internal = "pool-1.internal:8080";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 16, 0, 0, TimeSpan.Zero);
    private static readonly Guid FileId = Guid.Parse("0b0e5c3e-6a39-4d55-9a0b-3a5c0f6f8f21");

    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly IOfficeEngine _engine = Substitute.For<IOfficeEngine>();
    private readonly ITenantDirectory _tenants = Substitute.For<ITenantDirectory>();
    private WebApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> StartAsync(string? wopiBaseUrl = "http://gateway", bool verifyProof = true)
    {
        _tenants.Find("acme").Returns(new TenantInfo("acme", "Acme", TenantStatus.Active, [], "", ""));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.Configure<StorageOptions>(o =>
        {
            o.Office.Url = "https://office.example.com";
            o.Office.WopiBaseUrl = wopiBaseUrl;
            o.Office.VerifyProof = verifyProof;
        });
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton<IOfficeTickets, OfficeTickets>();
        builder.Services.AddSingleton(_engine);
        builder.Services.AddSingleton<TimeProvider>(new FixedTime(Now));
        builder.Services.AddSingleton(_tenants);
        var anonymous = Substitute.For<ITenantContext>(); // the editor names no tenant but the URL's
        anonymous.TenantId.Returns((string?)null);
        builder.Services.AddSingleton(anonymous);
        builder.Services.AddScoped(_ => Substitute.For<ITenantScopeInitializer>());
        builder.Services.AddSingleton(_sender);
        _app = builder.Build();
        _app.UseRouting();
        OfficeEndpoints.MapWopi(_app.MapGroup("/api/storage"));
        await _app.StartAsync(Ct);

        _sender.Send(Arg.Any<CheckFileInfoQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<WopiFileInfo>>(Info()));
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Host = Internal;
        return client;
    }

    private static HttpRequestMessage Call(string token, long? timestamp = null, HttpMethod? method = null, string path = "", string? @override = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, $"/api/storage/wopi/acme/files/{FileId}{path}?access_token={Uri.EscapeDataString(token)}");
        if (@override is not null) request.Headers.Add("X-WOPI-Override", @override);
        request.Headers.Add("X-WOPI-TimeStamp", (timestamp ?? Now.UtcDateTime.Ticks).ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("X-WOPI-Proof", "c2lnbmVk");
        return request;
    }

    [Fact]
    public async Task ASignedCallGetsCheckFileInfoInWopisOwnCase()
    {
        var client = await StartAsync();
        _engine.VerifyProofAsync(Arg.Any<WopiProof>(), Arg.Any<CancellationToken>()).Returns(true);

        var response = await client.SendAsync(Call("tok/1+2"), Ct);

        ((int)response.StatusCode).ShouldBe(200);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        json.RootElement.GetProperty("BaseFileName").GetString().ShouldBe("report.docx");
        json.RootElement.GetProperty("UserCanWrite").GetBoolean().ShouldBeFalse();
        response.Headers.GetValues("X-Robots-Tag").ShouldBe(["noindex, nofollow"]);
        // The URL the editor called (and signed) is on the WOPI base it was given, not the replica's internal host.
        await _engine.Received(1).VerifyProofAsync(Arg.Is<WopiProof>(p =>
            p.Url == $"http://gateway/api/storage/wopi/acme/files/{FileId}?access_token=tok%2F1%2B2"
            && p.AccessToken == "tok/1+2" && p.Timestamp == Now.UtcDateTime.Ticks && p.Proof == "c2lnbmVk"), Arg.Any<CancellationToken>());
        await _sender.Received(1).Send(Arg.Is<CheckFileInfoQuery>(q => q.Id == FileId && q.Token == "tok/1+2"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnsignedCallReachesNothing()
    {
        var client = await StartAsync();
        _engine.VerifyProofAsync(Arg.Any<WopiProof>(), Arg.Any<CancellationToken>()).Returns(false);

        var response = await client.SendAsync(Call("tok"), Ct);

        ((int)response.StatusCode).ShouldBe(500); // WOPI's answer to a failed proof
        await _sender.DidNotReceiveWithAnyArgs().Send(default(CheckFileInfoQuery)!, default);
    }

    [Fact]
    public async Task AnOldSignedCallIsRefusedBeforeTheEngineIsAsked()
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Call("tok", Now.AddMinutes(-21).UtcDateTime.Ticks), Ct);

        ((int)response.StatusCode).ShouldBe(500);
        await _engine.DidNotReceiveWithAnyArgs().VerifyProofAsync(default!, default);
    }

    [Fact]
    public async Task WithoutAWopiBaseTheProofUrlIsTheRequestsHost()
    {
        var client = await StartAsync(wopiBaseUrl: null);
        _engine.VerifyProofAsync(Arg.Any<WopiProof>(), Arg.Any<CancellationToken>()).Returns(true);

        await client.SendAsync(Call("tok"), Ct);

        await _engine.Received(1).VerifyProofAsync(Arg.Is<WopiProof>(p => p.Url.StartsWith($"http://{Internal}/api/storage/wopi/acme/")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ATokenComesBackAsItsTicketAndTheWopiSourceIsOnTheBase()
    {
        await StartAsync();
        var tickets = _app!.Services.GetRequiredService<IOfficeTickets>();
        var ticket = new OfficeTicket("acme", FileId, "ana", "آنا", "s1", "https://app.example.com");

        tickets.Unprotect(tickets.Protect(ticket, TimeSpan.FromHours(1))).ShouldBe(ticket);
        tickets.Unprotect("forged").ShouldBeNull();
        tickets.WopiSource("acme", FileId).AbsoluteUri.ShouldBe($"http://gateway/api/storage/wopi/acme/files/{FileId}");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-19, true)]
    [InlineData(-21, false)]
    [InlineData(4, true)]
    [InlineData(6, false)]
    public void ASignedCallIsFreshForTwentyMinutes(int minutes, bool fresh) =>
        WopiProofs.IsFresh(Now.AddMinutes(minutes).UtcDateTime.Ticks, Now, TimeSpan.FromMinutes(20)).ShouldBe(fresh);

    [Theory]
    [InlineData("/api/storage/wopi/acme/files/1", "?access_token=t", "http://gateway/api/storage/wopi/acme/files/1?access_token=t")]
    [InlineData("/platform/api/storage/wopi/acme/files/1/contents", "?access_token=t", "http://gateway/api/storage/wopi/acme/files/1/contents?access_token=t")]
    [InlineData("/api/storage/items/1", "", null)]
    public void TheCalledUrlIsRebuiltOnTheWopiBase(string path, string query, string? url) =>
        WopiProofs.CalledUrl("http://gateway/", path, query).ShouldBe(url);

    private async Task<HttpClient> SignedAsync()
    {
        var client = await StartAsync();
        _engine.VerifyProofAsync(Arg.Any<WopiProof>(), Arg.Any<CancellationToken>()).Returns(true);
        return client;
    }

    private static HttpRequestMessage Save(string lockId, byte[] body, bool autosave = false)
    {
        var request = Call("tok", method: HttpMethod.Post, path: "/contents", @override: "PUT");
        request.Headers.Add("X-WOPI-Lock", lockId);
        request.Headers.Add("X-COOL-WOPI-IsAutosave", autosave ? "true" : "false");
        request.Headers.Add("X-COOL-WOPI-Timestamp", "2026-12-02T16:00:00.000Z");
        request.Content = new ByteArrayContent(body);
        return request;
    }

    [Fact]
    public async Task ASaveAnswersItsTimeAndVersion()
    {
        var client = await SignedAsync();
        _sender.Send(Arg.Any<PutWopiFileCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<WopiSaveAnswer>>(new WopiSaveAnswer(WopiSaveOutcome.Saved, "L1", "v2", "2026-12-02T16:01:00.000Z")));

        var response = await client.SendAsync(Save("L1", [1, 2, 3], autosave: true), Ct);

        ((int)response.StatusCode).ShouldBe(200);
        response.Headers.GetValues("X-WOPI-ItemVersion").ShouldBe(["v2"]);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        json.RootElement.GetProperty("LastModifiedTime").GetString().ShouldBe("2026-12-02T16:01:00.000Z");
        await _sender.Received(1).Send(Arg.Is<PutWopiFileCommand>(c => c.Id == FileId && c.Token == "tok" && c.Lock == "L1" && c.Length == 3
            && c.Autosave && c.Timestamp == "2026-12-02T16:00:00.000Z"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ASaveWithTheWrongLockGetsTheCurrentOne()
    {
        var client = await SignedAsync();
        _sender.Send(Arg.Any<PutWopiFileCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<WopiSaveAnswer>>(new WopiSaveAnswer(WopiSaveOutcome.LockMismatch, "L1")));

        var response = await client.SendAsync(Save("L2", [1]), Ct);

        ((int)response.StatusCode).ShouldBe(409);
        response.Headers.GetValues("X-WOPI-Lock").ShouldBe(["L1"]);
    }

    [Fact]
    public async Task AStaleSaveIsCollaborasDocumentChanged()
    {
        var client = await SignedAsync();
        _sender.Send(Arg.Any<PutWopiFileCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<WopiSaveAnswer>>(new WopiSaveAnswer(WopiSaveOutcome.Stale, "L1")));

        var response = await client.SendAsync(Save("L1", [1]), Ct);

        ((int)response.StatusCode).ShouldBe(409);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        json.RootElement.GetProperty("COOLStatusCode").GetInt32().ShouldBe(1010);
    }

    [Fact]
    public async Task LocksAreOperationsOnTheFile()
    {
        var client = await SignedAsync();
        _sender.Send(Arg.Any<WopiLockCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<Result<WopiLockAnswer>>(call.Arg<WopiLockCommand>().Operation switch
            {
                WopiLockOperation.GetLock => new WopiLockAnswer(true, "L1"),
                WopiLockOperation.Lock => new WopiLockAnswer(false, "L1", "Locked by another editing session."),
                _ => new WopiLockAnswer(true, "L3"),
            }));

        var get = await client.SendAsync(Call("tok", method: HttpMethod.Post, @override: "GET_LOCK"), Ct);
        ((int)get.StatusCode).ShouldBe(200);
        get.Headers.GetValues("X-WOPI-Lock").ShouldBe(["L1"]);

        var locking = Call("tok", method: HttpMethod.Post, @override: "LOCK");
        locking.Headers.Add("X-WOPI-Lock", "L2");
        var refused = await client.SendAsync(locking, Ct);
        ((int)refused.StatusCode).ShouldBe(409);
        refused.Headers.GetValues("X-WOPI-Lock").ShouldBe(["L1"]);
        refused.Headers.GetValues("X-WOPI-LockFailureReason").ShouldBe(["Locked by another editing session."]);

        var relocking = Call("tok", method: HttpMethod.Post, @override: "LOCK");
        relocking.Headers.Add("X-WOPI-Lock", "L3");
        relocking.Headers.Add("X-WOPI-OldLock", "L1");
        ((int)(await client.SendAsync(relocking, Ct)).StatusCode).ShouldBe(200);
        await _sender.Received(1).Send(Arg.Is<WopiLockCommand>(c => c.Operation == WopiLockOperation.UnlockAndRelock && c.Lock == "L3" && c.OldLock == "L1"),
            Arg.Any<CancellationToken>());

        ((int)(await client.SendAsync(Call("tok", method: HttpMethod.Post, @override: "DELETE"), Ct)).StatusCode).ShouldBe(501);
    }

    [Fact]
    public async Task SaveAsATakenNameOffersAFreeOneInUtf7()
    {
        var client = await SignedAsync();
        _sender.Send(Arg.Any<PutRelativeWopiFileCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<WopiRelativeAnswer>>(new WopiRelativeAnswer(WopiRelativeOutcome.NameTaken, ValidTarget: "تقرير (2).docx")));
        var request = Call("tok", method: HttpMethod.Post, @override: "PUT_RELATIVE");
        request.Headers.Add("X-WOPI-RelativeTarget", "+BioGQgYxBkoGMQ-.docx");
        request.Content = new ByteArrayContent([1, 2]);

        var response = await client.SendAsync(request, Ct);

        ((int)response.StatusCode).ShouldBe(409);
        response.Headers.GetValues("X-WOPI-ValidRelativeTarget").ShouldBe(["+BioGQgYxBkoGMQ- (2).docx"]);
        await _sender.Received(1).Send(Arg.Is<PutRelativeWopiFileCommand>(c => c.RelativeTarget == "+BioGQgYxBkoGMQ-.docx" && c.SuggestedTarget == null
            && !c.Overwrite && c.Length == 2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaveAsAnswersTheNewFilesAddress()
    {
        var client = await SignedAsync();
        _sender.Send(Arg.Any<PutRelativeWopiFileCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<WopiRelativeAnswer>>(new WopiRelativeAnswer(WopiRelativeOutcome.Created, "report.pdf",
                new Uri("http://gateway/api/storage/wopi/acme/files/2?access_token=t"))));
        var request = Call("tok", method: HttpMethod.Post, @override: "PUT_RELATIVE");
        request.Headers.Add("X-WOPI-SuggestedTarget", ".pdf");
        request.Content = new ByteArrayContent([1]);

        var response = await client.SendAsync(request, Ct);

        ((int)response.StatusCode).ShouldBe(200);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        json.RootElement.GetProperty("Name").GetString().ShouldBe("report.pdf");
        json.RootElement.GetProperty("Url").GetString().ShouldBe("http://gateway/api/storage/wopi/acme/files/2?access_token=t");
    }

    [Fact]
    public async Task ARenameAnswersTheNameWithoutItsExtension()
    {
        var client = await SignedAsync();
        _sender.Send(Arg.Any<RenameWopiFileCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<WopiRenameAnswer>>(new WopiRenameAnswer(WopiRenameOutcome.Renamed, "summary")));
        var request = Call("tok", method: HttpMethod.Post, @override: "RENAME_FILE");
        request.Headers.Add("X-WOPI-RequestedName", "summary");
        request.Headers.Add("X-WOPI-Lock", "L1");

        var response = await client.SendAsync(request, Ct);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        json.RootElement.GetProperty("Name").GetString().ShouldBe("summary");
        await _sender.Received(1).Send(Arg.Is<RenameWopiFileCommand>(c => c.RequestedName == "summary" && c.Lock == "L1"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("report.docx", "report.docx")]
    [InlineData("a+b.docx", "a+-b.docx")]
    [InlineData("تقرير.docx", "+BioGQgYxBkoGMQ-.docx")]
    [InlineData("\u263A", "+Jjo-")]
    public void NamesGoBackInUtf7(string name, string header) => OfficeHeaders.ToUtf7(name).ShouldBe(header);

    private static WopiFileInfo Info() => new("report.docx", "owner-1", 10, "ana", "Ana", "v1", "2026-12-02T16:00:00.0000000Z",
        UserCanWrite: false, UserCanNotWriteRelative: true, UserCanRename: false, ReadOnly: true, SupportsLocks: false, SupportsGetLock: false,
        SupportsUpdate: false, SupportsRename: false, SupportsDeleteFile: false, PostMessageOrigin: null, HidePrintOption: false,
        HideSaveOption: true, HideExportOption: false, DisablePrint: false, DisableExport: false, DisableCopy: false,
        EnableOwnerTermination: false, IsAdminUser: false, BreadcrumbDocName: "report.docx");

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
