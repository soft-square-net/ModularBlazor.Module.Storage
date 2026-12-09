using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;

/// <summary>
/// A tenant's own connection ready to use: its options (with the secret key, unprotected for this process only), or the
/// reason it cannot be used (the key ring lost the key: re-enter the keys). <see cref="Stamp"/> changes with every save.
/// </summary>
internal sealed record TenantConnection(string Name, Guid Id, ConnectionSetting Setting, BlobConnectionOptions? Options, string? Problem, string Stamp);

/// <summary>What a store of blobs asks to find a tenant's own connection by name.</summary>
internal interface ITenantConnectionSource
{
    string? TenantId { get; }

    /// <summary>The tenant's own connection of this name, from memory or (after <see cref="IConnectionCache.MaxStaleness"/>) the database; null when there is none.</summary>
    TenantConnection? Find(string name);

    Task<TenantConnection?> FindAsync(string name, CancellationToken ct);

    Task<IReadOnlyList<TenantConnection>> AllAsync(CancellationToken ct);
}

/// <summary>
/// What the module remembers of every tenant's own connections between requests: the connections, with their keys
/// unprotected, for <see cref="IConnectionCache.MaxStaleness"/> or until a change in this process drops them. The keys live
/// in memory only for that long, and never leave the process.
/// </summary>
internal sealed class TenantConnectionCache(TimeProvider clock) : IConnectionCache
{
    private sealed record Entry(DateTimeOffset LoadedAt, IReadOnlyDictionary<string, TenantConnection> ByName);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public void Invalidate(string tenantId) => _entries.TryRemove(tenantId, out _);

    public bool TryGet(string tenantId, out IReadOnlyDictionary<string, TenantConnection> connections)
    {
        if (_entries.TryGetValue(tenantId, out var entry) && clock.GetUtcNow() - entry.LoadedAt < IConnectionCache.MaxStaleness)
        {
            connections = entry.ByName;
            return true;
        }
        connections = default!;
        return false;
    }

    public async Task<IReadOnlyDictionary<string, TenantConnection>> GetAsync(string tenantId,
        Func<CancellationToken, Task<IReadOnlyList<TenantConnection>>> load, CancellationToken ct)
    {
        if (TryGet(tenantId, out var cached)) return cached;
        var gate = _locks.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (TryGet(tenantId, out cached)) return cached;
            var list = await load(ct);
            var byName = list.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            _entries[tenantId] = new Entry(clock.GetUtcNow(), byName);
            return byName;
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>
/// The current tenant's own connections (a scope of the tenant): read from its database, their secret keys unprotected
/// through <see cref="ISecretVault"/>, and kept in <see cref="TenantConnectionCache"/>. Outside a tenant there are none.
/// The store is made only when a tenant's connections are read: its database context is the tenant's own and cannot be made
/// without a tenant, and the anonymous signed link (<c>/links/{token}</c>) runs without one.
/// </summary>
internal sealed class TenantConnectionReader(Func<IStorageStore> store, ITenantContext tenant, TenantConnectionCache cache, ILoggerFactory loggers,
    ISecretVault? vault = null) : ITenantConnectionSource
{
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.Audit");

    public string? TenantId => tenant.TenantId;

    public TenantConnection? Find(string name)
    {
        if (TenantId is not { Length: > 0 } id) return null;
        if (!cache.TryGet(id, out var all))
        {
            // Synchronous callers (the stores of blobs) wait for the one read; it runs again only every MaxStaleness.
            all = Task.Run(() => cache.GetAsync(id, LoadAsync, CancellationToken.None)).GetAwaiter().GetResult();
        }
        return all.TryGetValue(name?.Trim() ?? "", out var found) ? found : null;
    }

    public async Task<TenantConnection?> FindAsync(string name, CancellationToken ct) =>
        (await AllCoreAsync(ct)).TryGetValue(name?.Trim() ?? "", out var found) ? found : null;

    public async Task<IReadOnlyList<TenantConnection>> AllAsync(CancellationToken ct) => [.. (await AllCoreAsync(ct)).Values.OrderBy(c => c.Name, StringComparer.Ordinal)];

    private async Task<IReadOnlyDictionary<string, TenantConnection>> AllCoreAsync(CancellationToken ct) =>
        TenantId is not { Length: > 0 } id ? new Dictionary<string, TenantConnection>() : await cache.GetAsync(id, LoadAsync, ct);

    private async Task<IReadOnlyList<TenantConnection>> LoadAsync(CancellationToken ct)
    {
        var tenantId = TenantId!;
        var list = new List<TenantConnection>();
        foreach (var setting in await store().ConnectionSettingsReadOnlyAsync(ct))
        {
            string? secret = null, problem = null;
            if (setting.Mode == CredentialMode.Keys)
            {
                try
                {
                    if (vault is null) throw new InvalidOperationException("The host has no secret vault.");
                    secret = setting.HasSecret ? await vault.RevealAsync(ConnectionSecrets.ScopeOf(tenantId, setting.Id), setting.SecretRef!, ct) : null;
                    if (secret is null) problem = $"The connection '{setting.Name}' has no secret key: enter its keys again.";
                }
                catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or InvalidOperationException or KeyNotFoundException)
                {
                    // The key ring that protected the secret is gone (or is another one). Say so, without the exception's text.
                    _log.LogWarning("Storage: the secret key of connection {Connection} of tenant {Tenant} cannot be unprotected ({Type}); its keys must be entered again.",
                        setting.Name, tenantId, e.GetType().Name);
                    problem = $"The secret key of the connection '{setting.Name}' cannot be read (the server's key ring changed): enter its keys again.";
                }
            }
            list.Add(new TenantConnection(setting.Name, setting.Id, setting, problem is null ? Options(setting, secret) : null, problem, setting.Stamp));
        }
        return list;
    }

    internal static BlobConnectionOptions Options(ConnectionSetting c, string? secret) => new()
    {
        Kind = BlobConnectionKind.S3,
        ServiceUrl = c.ServiceUrl,
        Region = c.Region,
        ForcePathStyle = c.ForcePathStyle,
        PublicUrl = c.PublicUrl,
        StorageClass = c.StorageClass,
        Provider = c.Provider.ToString(),
        CredentialMode = c.Mode,
        AccessKey = c.Mode == CredentialMode.Keys ? c.AccessKey : null,
        SecretKey = secret,
        RoleArn = c.RoleArn,
        ExternalId = c.ExternalId
    };
}
