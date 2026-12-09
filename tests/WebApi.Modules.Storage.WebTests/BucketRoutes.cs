using System.Net;
using System.Net.Http.Json;
using Ardalis.Result;
using Carter;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using soft.square.net.WebApi.Modules.Storage.Web;
using soft.square.net.WebApi.Modules.Storage.Web.Buckets;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>
/// Bucket administration: every <c>/admin/...</c> route needs <c>platform.modules.manage</c> and runs without a tenant;
/// <c>/placement</c> is read by Storage admins too. A tenant's placement runs in a scope of the tenant the URL names.
/// </summary>
public sealed class BucketRoutes : IAsyncDisposable
{
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly ITenantDirectory _tenants = Substitute.For<ITenantDirectory>();
    private WebApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    [Fact]
    public void AdminRoutesNeedThePlatformPermissionAndNoTenant()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(_sender);
        builder.Services.AddSingleton(_tenants);
        var app = builder.Build();
        new StorageRoutes().AddRoutes(app);
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();

        var admin = endpoints.Where(e => e.RoutePattern.RawText!.StartsWith("/admin/") && !e.RoutePattern.RawText.StartsWith("/admin/quotas") && !e.RoutePattern.RawText.StartsWith("/admin/costs") && !e.RoutePattern.RawText.StartsWith("/admin/prices")).ToList();
        admin.Count.ShouldBe(25); // 16 bucket routes + 9 per-tenant connection routes
        foreach (var endpoint in admin)
        {
            AnyOf(endpoint).ShouldBe([PlatformPermissions.ModulesManage], endpoint.RoutePattern.RawText);
            endpoint.Metadata.GetMetadata<TenantOptionalMetadata>().ShouldNotBeNull(endpoint.RoutePattern.RawText);
        }

        var placement = endpoints.Single(e => e.RoutePattern.RawText == "/placement");
        AnyOf(placement).ShouldBe([StoragePermissions.Admin, PlatformPermissions.ModulesManage]);
        placement.Metadata.GetMetadata<TenantOptionalMetadata>().ShouldBeNull();
        app.DisposeAsync().AsTask().Wait(Ct);
    }

    [Fact]
    public void ConnectionRoutesNeedTheConnectionsPermissionInATenant()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(_sender);
        builder.Services.AddSingleton(_tenants);
        var app = builder.Build();
        new StorageRoutes().AddRoutes(app);
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();

        var own = endpoints.Where(e => e.RoutePattern.RawText!.StartsWith("/connections") || e.RoutePattern.RawText == "/attach").ToList();
        own.Count.ShouldBe(9);
        foreach (var endpoint in own)
        {
            AnyOf(endpoint).ShouldBe([StoragePermissions.Connections, PlatformPermissions.ModulesManage], endpoint.RoutePattern.RawText);
            endpoint.Metadata.GetMetadata<TenantOptionalMetadata>().ShouldBeNull(endpoint.RoutePattern.RawText);
        }
        StoragePermissions.All.Single(p => p.Name == StoragePermissions.Connections).BlockedWhileActing.ShouldBeTrue();
        app.DisposeAsync().AsTask().Wait(Ct);
    }

    [Fact]
    public void NoConnectionResponseCanCarryASecret()
    {
        // The only things a GET can return are these shapes; none has a field for a key or its vault reference.
        var fields = new[] { typeof(ConnectionDto), typeof(ConnectionProbeDto), typeof(ProbeStepDto), typeof(BucketCreatedDto) }
            .SelectMany(t => t.GetProperties().Select(p => p.Name)).ToList();
        fields.ShouldNotContain("SecretKey");
        fields.ShouldNotContain("SecretRef");
        fields.ShouldNotContain("SecretAccessKey");
        fields.ShouldNotContain("AdminSecretKey");
        fields.ShouldContain("HasSecretKey");

        var json = System.Text.Json.JsonSerializer.Serialize(new ConnectionDto("archive-hot", "S3", "http://minio:9000", null, null, true, "****0001", true, true, null, null));
        json.ShouldNotContain("example-secret");
        json.ShouldContain("\"hasSecretKey\":true", Case.Insensitive);
    }

    private static IReadOnlyList<string> AnyOf(Endpoint endpoint) =>
        endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>().SelectMany(p => p.Requirements).OfType<PermissionRequirement>().Single().AnyOf;

    private async Task<HttpClient> StartAsync()
    {
        _tenants.Find("acme").Returns(new TenantInfo("acme", "Acme", TenantStatus.Active, [], "", ""));
        _tenants.Find("gone").Returns(new TenantInfo("gone", "Gone", TenantStatus.Suspended, [], "", ""));
        _tenants.All.Returns([new TenantInfo("acme", "Acme", TenantStatus.Active, [], "", ""), new TenantInfo("gone", "Gone", TenantStatus.Suspended, [], "", "")]);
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
        BucketEndpoints.MapPlatform(storage);
        BucketEndpoints.MapTenant(storage);
        await _app.StartAsync(Ct);
        return _app.GetTestClient();
    }

    private static PlacementDto Placement(string tenant) => new(tenant, "minio", "S3", "news", "", null, 1, 0, ["Hot"], null);

    [Fact]
    public async Task ATenantsPlacementIsSetInThatTenant()
    {
        var client = await StartAsync();
        _sender.Send(Arg.Any<SetPlacementCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<PlacementDto>>(Placement("acme")));

        var set = await client.PutAsJsonAsync("/api/storage/admin/tenants/acme/placement", new SetPlacementRequest("minio", "news", null, 10), Ct);
        set.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await set.Content.ReadFromJsonAsync<PlacementDto>(Ct))!.TenantId.ShouldBe("acme");
        await _sender.Received(1).Send(Arg.Is<SetPlacementCommand>(c => c.Connection == "minio" && c.Bucket == "news" && c.Quota == 10), Arg.Any<CancellationToken>());

        (await client.PutAsJsonAsync("/api/storage/admin/tenants/gone/placement", new SetPlacementRequest(null, null, null, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/storage/admin/tenants/nobody/placement", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TheTenantListHasActiveTenantsOnly()
    {
        var client = await StartAsync();
        _sender.Send(Arg.Any<GetPlacementQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<PlacementDto>>(Placement("acme")));
        var list = await client.GetFromJsonAsync<List<PlacementDto>>("/api/storage/admin/tenants", Ct);
        list!.Select(p => p.TenantId).ShouldBe(["acme"]);
    }

    [Fact]
    public async Task ABucketInUseAnswers409()
    {
        var client = await StartAsync();
        _sender.Send(Arg.Any<DeleteBucketCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result>(Result.Conflict("New files go to this bucket (default).")));
        var response = await client.DeleteAsync("/api/storage/admin/connections/minio/buckets/storage", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("New files go to this bucket");
    }

    private static MoveDto MoveOf(string tenant, MoveStatus? status = null) => new(tenant, new MovePlanDto(0, 0, [], []), status is null ? null
        : new MoveJobDto(Guid.NewGuid(), status.Value, null, false, 4, 400, 1, 100, 0, null, DateTimeOffset.UnixEpoch, "root", DateTimeOffset.UnixEpoch, null));

    [Fact]
    public async Task AMoveIsStartedControlledAndReadInThatTenant()
    {
        var client = await StartAsync();
        _sender.Send(Arg.Any<StartMoveCommand>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<MoveDto>>(MoveOf("acme", MoveStatus.Running)));
        _sender.Send(Arg.Any<GetMoveQuery>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<MoveDto>>(MoveOf("acme")));
        _sender.Send(Arg.Any<ControlMoveCommand>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<Result<MoveDto>>(MoveOf("acme", MoveStatus.Paused)));

        var started = await client.PostAsJsonAsync("/api/storage/admin/tenants/acme/move", new StartMoveRequest("minio|old|", true), Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await started.Content.ReadFromJsonAsync<MoveDto>(Ct))!.Job!.Status.ShouldBe(MoveStatus.Running);
        await _sender.Received(1).Send(Arg.Is<StartMoveCommand>(c => c.Source == "minio|old|" && c.KeepOldCopies), Arg.Any<CancellationToken>());

        (await client.GetFromJsonAsync<MoveDto>("/api/storage/admin/tenants/acme/move", Ct))!.TenantId.ShouldBe("acme");

        foreach (var (action, expected) in new[] { ("pause", MoveControl.Pause), ("resume", MoveControl.Resume), ("cancel", MoveControl.Cancel) })
        {
            (await client.PostAsync($"/api/storage/admin/tenants/acme/move/{action}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await _sender.Received(1).Send(Arg.Is<ControlMoveCommand>(c => c.Action == expected), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task AMoveOfASuspendedOrUnknownTenantIs404AndASecondMoveIs409()
    {
        var client = await StartAsync();
        (await client.GetAsync("/api/storage/admin/tenants/gone/move", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/storage/admin/tenants/nobody/move", new StartMoveRequest(null, false), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsync("/api/storage/admin/tenants/gone/move/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await _sender.DidNotReceiveWithAnyArgs().Send(default(StartMoveCommand)!, default);

        _sender.Send(Arg.Any<StartMoveCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<MoveDto>>(Result<MoveDto>.Conflict("A move of this tenant's files is already under way.")));
        var second = await client.PostAsJsonAsync("/api/storage/admin/tenants/acme/move", new StartMoveRequest(null, false), Ct);
        second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }
}
