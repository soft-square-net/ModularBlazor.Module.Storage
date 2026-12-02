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

    private static HttpRequestMessage Call(string token, long? timestamp = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/storage/wopi/acme/files/{FileId}?access_token={Uri.EscapeDataString(token)}");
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
