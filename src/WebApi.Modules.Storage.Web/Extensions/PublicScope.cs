using soft.square.net.WebApi.Contracts.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace soft.square.net.WebApi.Modules.Storage.Web.Extensions;

/// <summary>
/// Anonymous endpoints name their tenant in the URL (an &lt;img&gt; or a link sends no header); each request runs in a
/// scope of that tenant, and a tenant named by the request itself must be the same. Anything else is 404.
/// </summary>
internal static class PublicScope
{
    public static async Task<Results<T, ProblemHttpResult>> InTenantAsync<T>(HttpContext http, string tenantId,
        Func<ISender, Task<Results<T, ProblemHttpResult>>> run) where T : IResult
    {
        var services = http.RequestServices;
        var info = Find(services, tenantId);
        if (info is null) return NotFound();
        await using var scope = services.CreateTenantScope(info);
        return await run(scope.ServiceProvider.GetRequiredService<ISender>());
    }

    /// <summary>The same for endpoints with several kinds of answers (a redirect, a stream, a problem).</summary>
    public static async Task<IResult> InTenantAsync(HttpContext http, string tenantId, Func<ISender, Task<IResult>> run)
    {
        var services = http.RequestServices;
        var info = Find(services, tenantId);
        if (info is null) return NotFound();
        // A stream answered from the scope is read after the delegate returns: the scope ends with the response.
        var scope = services.CreateTenantScope(info);
        http.Response.RegisterForDisposeAsync(scope);
        return await run(scope.ServiceProvider.GetRequiredService<ISender>());
    }

    private static TenantInfo? Find(IServiceProvider services, string tenantId)
    {
        var info = services.GetRequiredService<ITenantDirectory>().Find(tenantId);
        var requested = services.GetRequiredService<ITenantContext>().TenantId;
        return info is not { IsActive: true } || requested is not null && !string.Equals(requested, info.Id, StringComparison.OrdinalIgnoreCase)
            ? null : info;
    }

    private static ProblemHttpResult NotFound() => TypedResults.Problem("Not found.", statusCode: StatusCodes.Status404NotFound);
}
