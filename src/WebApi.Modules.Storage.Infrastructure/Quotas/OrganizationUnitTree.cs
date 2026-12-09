using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using soft.square.net.Organization.Contracts;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Quotas;

/// <summary>
/// <see cref="IUnitTree"/> over Organization's local read API (the deployment's replica of the org tree) through the gateway
/// (<c>{Storage:Quotas:OrganizationApiBaseUrl}/api/organization/local/...</c>), with <see cref="HttpUnitDirectory"/>, never in
/// process. The call carries the caller's access token and tenant; a background run (the sweeper) has none, so it sees no tree and
/// leaves the nodes as they are. The tree and the primary units are kept per tenant for <see cref="QuotaSettings.UnitCache"/>.
/// </summary>
internal sealed class OrganizationUnitTree(IHttpClientFactory clients, IHttpContextAccessor accessor, ITenantContext tenant, IMemoryCache cache,
    IOptions<StorageOptions> options) : IUnitTree
{
    public const string ClientName = "storage-organization";
    public const string Route = "/api/organization/";

    private sealed record Snapshot(IReadOnlyList<UnitInfo> Units, IReadOnlyDictionary<string, Guid> Primary);

    public async Task<IReadOnlyList<UnitInfo>> ListAsync(CancellationToken ct) => (await LoadAsync(ct, withPrimary: false))?.Units ?? [];

    public async Task<Guid?> PrimaryUnitOfAsync(string userId, CancellationToken ct) =>
        (await LoadAsync(ct, withPrimary: true)) is { } s && s.Primary.TryGetValue(userId, out var unit) ? unit : null;

    private async Task<Snapshot?> LoadAsync(CancellationToken ct, bool withPrimary)
    {
        var settings = options.Value.Quotas;
        if (string.IsNullOrWhiteSpace(settings.OrganizationApiBaseUrl)) return null;
        var key = $"storage-units|{tenant.TenantId}";
        if (cache.TryGetValue(key, out Snapshot? known) && known is not null && (!withPrimary || known.Primary.Count > 0 || known.Units.Count == 0)) return known;

        var incoming = accessor.HttpContext?.Request;
        var authorization = incoming?.Headers.Authorization.ToString() is { Length: > 0 } value ? value : null;
        if (authorization is null) return known; // a background run has no caller to ask on behalf of
        using var http = clients.CreateClient(ClientName);
        http.BaseAddress = new Uri(settings.OrganizationApiBaseUrl.TrimEnd('/') + Route);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
        if (tenant.TenantId is { } tenantId) http.DefaultRequestHeaders.TryAddWithoutValidation(TenancyNames.Header, tenantId);
        var directory = new HttpUnitDirectory(http);
        try
        {
            var all = await directory.ListAsync(ct);
            var units = all.Where(u => u.InTenant).Select(u => new UnitInfo(u.Id, u.ParentId, u.Path, string.IsNullOrWhiteSpace(u.NameEn) ? u.NameAr : u.NameEn)).ToList();
            var primary = new Dictionary<string, Guid>(StringComparer.Ordinal);
            if (withPrimary)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var unit in units)
                    foreach (var m in await directory.MembersOfAsync(unit.Id, ct))
                        if (m.Primary && m.From <= now && (m.To is null || m.To > now)) primary[m.Subject] = unit.Id;
            }
            var snapshot = new Snapshot(units, primary);
            if (settings.UnitCache > TimeSpan.Zero) cache.Set(key, snapshot, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = settings.UnitCache, Size = 1 });
            return snapshot;
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or NotSupportedException
                                      || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Organization cannot be reached: quotas fall back to the tenant's and the users' until it can.
            return known;
        }
    }
}
