using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.Web;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>Who may call the quota routes: managers of a unit read and set quotas; only a Storage admin turns enforcement on.</summary>
public sealed class QuotaRoutes
{
    private static List<RouteEndpoint> Endpoints()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(Substitute.For<Mediator.ISender>());
        builder.Services.AddSingleton(Substitute.For<ITenantDirectory>());
        var app = builder.Build();
        new StorageRoutes().AddRoutes(app);
        return ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
    }

    private static IReadOnlyList<string> AnyOf(Endpoint endpoint) =>
        endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>().SelectMany(p => p.Requirements).OfType<PermissionRequirement>().Single().AnyOf;

    [Fact]
    public void ManagingQuotasNeedsThePermissionOrAStorageAdmin()
    {
        var manage = Endpoints().Where(e => e.RoutePattern.RawText!.StartsWith("/admin/quotas") && e.RoutePattern.RawText != "/admin/quotas/enforcing").ToList();

        manage.Count.ShouldBe(5);
        foreach (var endpoint in manage)
            AnyOf(endpoint).ShouldBe([StoragePermissions.Admin, StoragePermissions.QuotaManage], endpoint.RoutePattern.RawText);
    }

    [Fact]
    public void OnlyAStorageAdminTurnsEnforcementOn()
    {
        var enforcing = Endpoints().Single(e => e.RoutePattern.RawText == "/admin/quotas/enforcing");
        AnyOf(enforcing).ShouldBe([StoragePermissions.Admin]);
    }

    [Fact]
    public void TheStatusAndBindingRoutesAreForSignedInUsers()
    {
        var all = Endpoints();
        all.ShouldContain(e => e.RoutePattern.RawText == "/quotas/status");
        all.ShouldContain(e => e.RoutePattern.RawText == "/items/{id:guid}/unit");
        all.Single(e => e.RoutePattern.RawText == "/quotas/status").Metadata.GetMetadata<TenantOptionalMetadata>().ShouldBeNull();
    }
}
