using Ardalis.Result;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;
using soft.square.net.WebApi.Modules.Storage.Web.Images;
using soft.square.net.WebApi.Modules.Storage.Web.Items;
using soft.square.net.WebApi.Modules.Storage.Web.Sharing;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>
/// MD3a: every route of a withdrawn file answers 410 Gone with <c>Cache-Control: no-store</c> (the module's problems
/// filter sets it), the public and version-addressed ones included; the use cases are substituted to answer Gone.
/// </summary>
public sealed class WithdrawnRoutes : IAsyncDisposable
{
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly ITenantDirectory _tenants = Substitute.For<ITenantDirectory>();
    private WebApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> StartAsync()
    {
        _tenants.Find("acme").Returns(new TenantInfo("acme", "Acme", TenantStatus.Active, [], "", ""));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_tenants);
        var anonymous = Substitute.For<ITenantContext>();
        anonymous.TenantId.Returns((string?)null);
        builder.Services.AddSingleton(anonymous);
        builder.Services.AddScoped(_ => Substitute.For<ITenantScopeInitializer>());
        builder.Services.AddSingleton(_sender);
        _app = builder.Build();
        _app.UseRouting();
        var storage = _app.MapGroup("/api/storage").AddEndpointFilter<StorageProblemsFilter>();
        ItemEndpoints.Map(storage);
        ItemEndpoints.MapReadOne(storage);
        ImageEndpoints.Map(storage);
        ShareEndpoints.MapAnonymous(storage);
        ImageEndpoints.MapAnonymous(storage);
        await _app.StartAsync(Ct);

        _sender.Send(Arg.Any<GetFileContentQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<FileContent>>(Gone.Of<FileContent>("lead.jpg")));
        _sender.Send(Arg.Any<GetDownloadLinkQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<DownloadLink>>(Gone.Of<DownloadLink>("lead.jpg")));
        _sender.Send(Arg.Any<OpenPublicFileQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<DownloadLink>>(Gone.Of<DownloadLink>("lead.jpg")));
        _sender.Send(Arg.Any<OpenSharedFileQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<DownloadLink>>(Gone.Of<DownloadLink>("lead.jpg")));
        _sender.Send(Arg.Any<GetRenditionQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<RenditionResult>>(Gone.Of<RenditionResult>("lead.jpg")));
        _sender.Send(Arg.Any<GetImageInfoQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<ImageInfo>>(Gone.Of<ImageInfo>("lead.jpg")));
        _sender.Send(Arg.Any<GetPublicImageInfoQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<ImageInfo>>(Gone.Of<ImageInfo>("lead.jpg")));
        return _app.GetTestClient();
    }

    public static TheoryData<string> Routes() => new()
    {
        "/api/storage/items/{0}/content",
        "/api/storage/items/{0}/content?version=2",
        "/api/storage/items/{0}/link",
        "/api/storage/items/{0}/image",
        "/api/storage/images/acme/{0}",
        "/api/storage/images/acme/{0}?fileVersion=2",
        "/api/storage/public/acme/{0}/lead.jpg",
        "/api/storage/public/acme/{0}/v2/lead.jpg",
        "/api/storage/public/acme/{0}/640x360/lead.webp?v=0a1b2c3d4e5f",
        "/api/storage/public/acme/{0}/v2/640x360/lead.webp?v=0a1b2c3d4e5f",
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task AWithdrawnFileIsGoneAndNotCached(string route)
    {
        var client = await StartAsync();

        var response = await client.GetAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, route, Guid.NewGuid()), Ct);

        ((int)response.StatusCode).ShouldBe(410);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.ShouldContain("withdrawn");
        body.ShouldNotContain(Gone.Marker);
    }

    [Fact]
    public async Task ASharedLinkToAWithdrawnFileIsGone()
    {
        var client = await StartAsync();
        var path = $"/api/storage/shares/acme/token-1/files/{Guid.NewGuid()}/link";

        var response = await client.GetAsync(path, Ct);

        ((int)response.StatusCode).ShouldBe(410);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
