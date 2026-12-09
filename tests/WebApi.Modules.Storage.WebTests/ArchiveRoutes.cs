using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;
using soft.square.net.WebApi.Modules.Storage.Web;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>The archive plumbing's routes: who may choose a folder's place, and the export ticket seal.</summary>
public sealed class ArchiveRoutes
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
    public void ChoosingAFoldersPlaceNeedsTheConnectionRightsOrAPlatformAdmin()
    {
        var all = Endpoints();
        foreach (var method in new[] { "PUT", "DELETE" })
        {
            var endpoint = all.Single(e => e.RoutePattern.RawText == "/folders/{id:guid}/placement" && Methods(e).Contains(method));
            AnyOf(endpoint).ShouldBe([StoragePermissions.Connections, PlatformPermissions.ModulesManage], method);
        }
        // reading it is for the people who use Storage
        var read = all.Single(e => e.RoutePattern.RawText == "/folders/{id:guid}/placement" && Methods(e).Contains("GET"));
        AnyOf(read).ShouldBe([StoragePermissions.Access, StoragePermissions.Admin]);
    }

    [Theory]
    [InlineData("/collections", "POST")]
    [InlineData("/fixity", "GET")]
    [InlineData("/fixity/run", "POST")]
    [InlineData("/items/{id:guid}/export-ticket", "POST")]
    [InlineData("/imports", "POST")]
    [InlineData("/imports/{id:guid}", "GET")]
    [InlineData("/imports", "GET")]
    public void TheArchiveRoutesAreForPeopleWhoUseStorage(string pattern, string method)
    {
        var endpoint = Endpoints().Single(e => e.RoutePattern.RawText == pattern && Methods(e).Contains(method));
        AnyOf(endpoint).ShouldBe([StoragePermissions.Access, StoragePermissions.Admin]); // the use cases ask for more where they must
    }

    private static IReadOnlyCollection<string> Methods(Endpoint e) => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];

    private static ExportTicketData Data() => new(Guid.NewGuid(), "globex", "acme", Guid.NewGuid(), 1, "t/globex/k", "host|b|", true, "report.pdf", "application/pdf", 10,
        new string('A', 64), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5), "ana");

    [Fact]
    public void ATicketRoundTripsAndNothingElseOpens()
    {
        var tickets = new ExportTickets(new EphemeralDataProtectionProvider());
        var data = Data();

        var text = tickets.Protect(data);

        tickets.Unprotect(text).ShouldBe(data);
        tickets.Unprotect(text + "x").ShouldBeNull(); // altered
        tickets.Unprotect("").ShouldBeNull();
        tickets.Unprotect("not a ticket").ShouldBeNull();
        new ExportTickets(new EphemeralDataProtectionProvider()).Unprotect(text).ShouldBeNull(); // another key ring
    }

    [Fact]
    public void ADownloadTokenIsNotATicket()
    {
        var provider = new EphemeralDataProtectionProvider();
        var other = provider.CreateProtector("soft.square.net.storage.wopi.v1").Protect("{}");

        new ExportTickets(provider).Unprotect(other).ShouldBeNull();
    }
}
