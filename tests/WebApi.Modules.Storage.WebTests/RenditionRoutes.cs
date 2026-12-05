using Ardalis.Result;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;
using soft.square.net.WebApi.Modules.Storage.Web.Images;
using soft.square.net.WebApi.Modules.Storage.Web.Sharing;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>
/// <c>GET /public/{tenant}/{fileId}/{w}x{h}/{slug}.{ext}?v=</c> next to the public file route: which route answers, the
/// immutable bytes, the redirect to the current version; the use case is substituted.
/// </summary>
public sealed class RenditionRoutes : IAsyncDisposable
{
    private const string Version = "0a1b2c3d4e5f";
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly ITenantDirectory _tenants = Substitute.For<ITenantDirectory>();
    private WebApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpResponseMessage> GetAsync(string path, string? ifNoneMatch = null)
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
        var storage = _app.MapGroup("/api/storage");
        ShareEndpoints.MapAnonymous(storage);
        ImageEndpoints.MapAnonymous(storage);
        await _app.StartAsync(Ct);

        _sender.Send(Arg.Any<GetRenditionQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.Arg<GetRenditionQuery>();
            // Version 9 of a file is one nobody pins (any more).
            var result = query.FileVersion == 9 ? new RenditionResult(null, Renditions.ContentType(query.Format), Version, Unpinned: true)
                : query.Version == Version
                ? new RenditionResult(new BlobContent(new MemoryStream([1, 2, 3]), 3), Renditions.ContentType(query.Format), Version)
                : new RenditionResult(null, Renditions.ContentType(query.Format), Version);
            return new ValueTask<Result<RenditionResult>>(result);
        });
        _sender.Send(Arg.Any<OpenPublicFileQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<DownloadLink>>(new DownloadLink(new Uri("/api/storage/links/x", UriKind.Relative), DateTimeOffset.UtcNow)));

        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (ifNoneMatch is not null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return await _app.GetTestClient().SendAsync(request, Ct);
    }

    [Fact]
    public async Task TheCurrentVersionIsServedImmutable()
    {
        var file = Guid.NewGuid();

        var response = await GetAsync($"/api/storage/public/acme/{file}/640x360/cairo-metro.webp?v={Version}");

        ((int)response.StatusCode).ShouldBe(200);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("image/webp");
        response.Headers.CacheControl!.ToString().ShouldBe("public, max-age=31536000, immutable");
        response.Headers.ETag!.Tag.ShouldBe($"\"{Version}-640x360-webp\"");
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe([1, 2, 3]);
        await _sender.Received(1).Send(new GetRenditionQuery(file, 640, 360, RenditionFormat.Webp, Version), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARevalidationGetsNotModified()
    {
        var response = await GetAsync($"/api/storage/public/acme/{Guid.NewGuid()}/640x360/a.jpg?v={Version}", $"\"{Version}-640x360-jpg\"");
        ((int)response.StatusCode).ShouldBe(304);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?v=000000000000")]
    public async Task AnOldOrMissingVersionRedirectsToTheCurrentUrl(string query)
    {
        var file = Guid.NewGuid();

        var response = await GetAsync($"/api/storage/public/acme/{file}/1200x630/%D9%85%D8%AA%D8%B1%D9%88.jpg{query}");

        ((int)response.StatusCode).ShouldBe(302);
        response.Headers.CacheControl!.ToString().ShouldBe("public, max-age=60");
        Uri.UnescapeDataString(response.Headers.Location!.OriginalString).ShouldBe($"/api/storage/public/acme/{file}/1200x630/مترو.jpg?v={Version}");
    }

    [Theory]
    [InlineData("640x360/Cairo.webp")]  // not a slug
    [InlineData("640x360/cairo.gif")]   // not a rendition format
    [InlineData("640x360/cairo")]       // no format
    public async Task BadNamesAreNotFound(string tail)
    {
        var response = await GetAsync($"/api/storage/public/acme/{Guid.NewGuid()}/{tail}?v={Version}");
        ((int)response.StatusCode).ShouldBe(404);
        await _sender.DidNotReceive().Send(Arg.Any<GetRenditionQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnotherTenantsNameIsNotFound()
    {
        var response = await GetAsync($"/api/storage/public/globex/{Guid.NewGuid()}/640x360/a.webp?v={Version}");
        ((int)response.StatusCode).ShouldBe(404);
    }

    [Fact]
    public async Task TheFilesOwnAddressStillRedirectsToItsBytes()
    {
        var response = await GetAsync($"/api/storage/public/acme/{Guid.NewGuid()}/640x360.png");

        ((int)response.StatusCode).ShouldBe(302);
        response.Headers.Location!.OriginalString.ShouldBe("/api/storage/links/x");
        await _sender.DidNotReceive().Send(Arg.Any<GetRenditionQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APinnedVersionIsServedImmutableAtItsOwnAddress()
    {
        var file = Guid.NewGuid();

        var response = await GetAsync($"/api/storage/public/acme/{file}/v3/640x360/cairo-metro.webp?v={Version}");

        ((int)response.StatusCode).ShouldBe(200);
        response.Headers.CacheControl!.ToString().ShouldBe("public, max-age=31536000, immutable");
        await _sender.Received(1).Send(new GetRenditionQuery(file, 640, 360, RenditionFormat.Webp, Version, 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APinnedVersionWithAnOldHashStaysPinned()
    {
        var file = Guid.NewGuid();

        var response = await GetAsync($"/api/storage/public/acme/{file}/v3/640x360/cairo-metro.webp?v=000000000000");

        ((int)response.StatusCode).ShouldBe(302);
        response.Headers.Location!.OriginalString.ShouldBe($"/api/storage/public/acme/{file}/v3/640x360/cairo-metro.webp?v={Version}");
    }

    [Fact]
    public async Task AVersionNobodyPinsRedirectsToTheFilesCurrentUrl()
    {
        var file = Guid.NewGuid();

        var response = await GetAsync($"/api/storage/public/acme/{file}/v9/640x360/cairo-metro.webp?v={Version}");

        ((int)response.StatusCode).ShouldBe(302);
        response.Headers.CacheControl!.ToString().ShouldBe("public, max-age=60");
        response.Headers.Location!.OriginalString.ShouldBe($"/api/storage/public/acme/{file}/640x360/cairo-metro.webp?v={Version}");
    }

    [Fact]
    public async Task APinnedFileAddressAsksForThatVersion()
    {
        var file = Guid.NewGuid();

        var response = await GetAsync($"/api/storage/public/acme/{file}/v2/report.pdf");

        ((int)response.StatusCode).ShouldBe(302);
        await _sender.Received(1).Send(new OpenPublicFileQuery(file, 2), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("/api/storage/public/acme/f/v3/640x360/a.webp", "/api/storage/public/acme/f/640x360/a.webp")]
    [InlineData("/api/storage/public/acme/f/640x360/a.webp", "/api/storage/public/acme/f/640x360/a.webp")]
    public void TheUnpinnedPathDropsOnlyTheVersionSegment(string path, string expected) =>
        ImageEndpoints.UnpinnedPath(path).ShouldBe(expected);

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
