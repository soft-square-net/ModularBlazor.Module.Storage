using Ardalis.Result;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;
using soft.square.net.WebApi.Modules.Storage.Web.Sharing;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>
/// The <c>Location</c> of <c>GET /public/{tenant}/{fileId}/{name}</c> behind a gateway, which calls the replica by an
/// internal name, and the links the same tickets put in JSON: the route, the real <see cref="DownloadTickets"/> and a
/// substituted use case.
/// </summary>
public sealed class DownloadLinkAddresses : IAsyncDisposable
{
    private const string Internal = "pool-1.internal:8080";
    private static readonly DownloadTicket Ticket = new("acme", "t/acme/2026/11/blob", "صورة اختبار.png", "image/png", true);

    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly ITenantDirectory _tenants = Substitute.For<ITenantDirectory>();
    private WebApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The module's routes under /api/storage, as the host maps them, asked by the internal host name; the use case
    /// answers with <paramref name="link"/>.
    /// </summary>
    private async Task<HttpResponseMessage> OpenAsync(Func<IDownloadTickets, Uri> link, string pathBase = "", string? publicBaseUrl = null)
    {
        _tenants.Find("acme").Returns(new TenantInfo("acme", "Acme", TenantStatus.Active, [], "", ""));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.Configure<StorageOptions>(o => o.PublicBaseUrl = publicBaseUrl);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton<IDownloadTickets, DownloadTickets>();
        builder.Services.AddSingleton(_tenants);
        var anonymous = Substitute.For<ITenantContext>(); // an <img> names no tenant but the URL's
        anonymous.TenantId.Returns((string?)null);
        builder.Services.AddSingleton(anonymous);
        builder.Services.AddScoped(_ => Substitute.For<ITenantScopeInitializer>());
        builder.Services.AddSingleton(_sender);
        _app = builder.Build();
        if (pathBase.Length > 0) _app.UsePathBase(pathBase);
        _app.UseRouting();
        var storage = _app.MapGroup("/api/storage");
        ShareEndpoints.MapAnonymous(storage);
        storage.MapGet("/links/{token}", (string token) => Results.Ok()).WithName(DownloadTickets.RouteName);
        await _app.StartAsync(Ct);

        var tickets = _app.Services.GetRequiredService<IDownloadTickets>();
        _sender.Send(Arg.Any<OpenPublicFileQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Result<DownloadLink>>(new DownloadLink(link(tickets), DateTimeOffset.UtcNow.AddMinutes(10))));

        var request = new HttpRequestMessage(HttpMethod.Get, $"{pathBase}/api/storage/public/acme/{Guid.NewGuid()}/photo.png");
        request.Headers.Host = Internal;
        return await _app.GetTestClient().SendAsync(request, Ct);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/platform")]
    public async Task TheModulesOwnLinkIsAPathThatNeverNamesTheReplicasHost(string pathBase)
    {
        var response = await OpenAsync(t => t.LinkPath(Ticket, TimeSpan.FromMinutes(10)), pathBase);

        ((int)response.StatusCode).ShouldBe(302);
        response.Headers.CacheControl!.ToString().ShouldBe("public, max-age=60");
        var location = response.Headers.Location.ShouldNotBeNull();
        location.IsAbsoluteUri.ShouldBeFalse();
        location.OriginalString.ShouldStartWith($"{pathBase}/api/storage/links/");
        location.OriginalString.ShouldNotContain(Internal);
        // Whatever address the reader asked, the browser stays on it.
        new Uri(new Uri("https://news.example.test/api/storage/public/acme/1/photo.png"), location).Host.ShouldBe("news.example.test");
        var token = location.OriginalString.Split('/')[^1];
        _app!.Services.GetRequiredService<IDownloadTickets>().Unprotect(token).ShouldBe(Ticket);
    }

    [Fact]
    public async Task APresignedLinkIsSentExactlyAsItWasEscaped()
    {
        const string Presigned = "https://s3.example.test/bucket/t/acme/blob?response-content-disposition=inline%3B%20filename%3D%22a%20b.png%22&X-Amz-Credential=key%2F20261128&X-Amz-Signature=abc";

        var response = await OpenAsync(_ => new Uri(Presigned));

        ((int)response.StatusCode).ShouldBe(302);
        response.Headers.GetValues("Location").ShouldBe([Presigned]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task WithoutAPublicBaseUrlALinkHandedOutInJsonNamesTheHostOfTheRequest(string? publicBaseUrl)
    {
        Uri? handedOut = null;

        await OpenAsync(t => handedOut = t.Link(Ticket, TimeSpan.FromMinutes(10)), "/platform", publicBaseUrl);

        handedOut.ShouldNotBeNull().GetLeftPart(UriPartial.Authority).ShouldBe($"http://{Internal}");
        handedOut.AbsolutePath.ShouldStartWith("/platform/api/storage/links/");
    }

    [Theory]
    [InlineData("https://news.example.test", "", "https://news.example.test/api/storage/links/")]
    [InlineData(" https://news.example.test/ ", "", "https://news.example.test/api/storage/links/")]
    [InlineData("http://localhost:8280", "", "http://localhost:8280/api/storage/links/")]
    // The address stands for everything in front of /api/storage: its prefix is kept, and the replica's PathBase is not added.
    [InlineData("https://example.test/platform/", "", "https://example.test/platform/api/storage/links/")]
    [InlineData("https://example.test/platform", "/platform", "https://example.test/platform/api/storage/links/")]
    [InlineData("https://news.example.test", "/internal", "https://news.example.test/api/storage/links/")]
    [InlineData("https://{tenant}.example.test", "", "https://acme.example.test/api/storage/links/")]
    [InlineData("https://example.test/t/{Tenant}", "", "https://example.test/t/acme/api/storage/links/")]
    public async Task WithAPublicBaseUrlALinkHandedOutInJsonIsUnderIt(string publicBaseUrl, string pathBase, string expected)
    {
        Uri? handedOut = null;

        await OpenAsync(t => handedOut = t.Link(Ticket, TimeSpan.FromMinutes(10)), pathBase, publicBaseUrl);

        var link = handedOut.ShouldNotBeNull();
        link.IsAbsoluteUri.ShouldBeTrue();
        link.OriginalString.ShouldStartWith(expected);
        var token = link.OriginalString[expected.Length..];
        token.ShouldNotContain("/");
        _app!.Services.GetRequiredService<IDownloadTickets>().Unprotect(token).ShouldBe(Ticket);
    }

    [Theory]
    [InlineData("news.example.test")]
    [InlineData("/platform")]
    [InlineData("ftp://news.example.test")]
    [InlineData("https://news.example.test/?a=1")]
    [InlineData("https://news.example.test/#files")]
    [InlineData("https://user:secret@news.example.test")]
    [InlineData("https://{host}.example.test")]
    [InlineData("https://example.test/{tennant}")]
    public async Task AnUnusablePublicBaseUrlFailsNamingTheSetting(string publicBaseUrl)
    {
        InvalidOperationException? failure = null;

        await OpenAsync(t =>
        {
            failure = Should.Throw<InvalidOperationException>(() => t.Link(Ticket, TimeSpan.FromMinutes(10)));
            return t.LinkPath(Ticket, TimeSpan.FromMinutes(10));
        }, publicBaseUrl: publicBaseUrl);

        failure.ShouldNotBeNull().Message.ShouldContain("Storage:PublicBaseUrl");
    }

    [Theory]
    [InlineData("https://news.example.test/prefix")]
    [InlineData("not an address")]
    public async Task ThePublicRedirectStaysAPathWhateverThePublicBaseUrl(string publicBaseUrl)
    {
        var response = await OpenAsync(t => t.LinkPath(Ticket, TimeSpan.FromMinutes(10)), publicBaseUrl: publicBaseUrl);

        ((int)response.StatusCode).ShouldBe(302);
        response.Headers.Location.ShouldNotBeNull().OriginalString.ShouldStartWith("/api/storage/links/");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
