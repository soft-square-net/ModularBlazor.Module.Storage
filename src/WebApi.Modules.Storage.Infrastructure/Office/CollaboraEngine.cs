using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Office;

/// <summary>
/// Collabora Online as the office engine: reads its WOPI discovery (<c>{InternalUrl}/hosting/discovery</c>) and keeps it
/// for <see cref="OfficeSettings.DiscoveryLifetime"/>. A singleton of the module's container: its HTTP client and the
/// discovery are instance state, disposed with the container, so the module unloads cleanly.
/// </summary>
internal sealed class CollaboraEngine(IOptionsMonitor<StorageOptions> options, TimeProvider clock, ILogger<CollaboraEngine> logger)
    : IOfficeEngine, IDisposable
{
    /// <summary>After a failed proof, discovery is read again (the keys may have rotated), at most this often.</summary>
    private static readonly TimeSpan RefreshAfterFailure = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (WopiDiscovery Discovery, DateTimeOffset At, string From)? _cached;

    public async Task<IReadOnlyDictionary<string, bool>> ExtensionsAsync(CancellationToken ct) => (await DiscoveryAsync(false, ct)).Extensions;

    public async Task<OfficeAction?> ActionAsync(string extension, string preferred, CancellationToken ct) =>
        (await DiscoveryAsync(false, ct)).Action(extension, preferred);

    public async Task<bool> VerifyProofAsync(WopiProof proof, CancellationToken ct)
    {
        var discovery = await DiscoveryAsync(false, ct);
        if (WopiProofVerifier.Verify(proof, discovery.Current, discovery.Old)) return true;
        // The engine may have rotated its keys since we read them: read again (not more than once a minute) and retry.
        if (_cached is { } cached && clock.GetUtcNow() - cached.At < RefreshAfterFailure) return false;
        discovery = await DiscoveryAsync(true, ct);
        var holds = WopiProofVerifier.Verify(proof, discovery.Current, discovery.Old);
        if (!holds) logger.LogWarning("A WOPI request failed the proof check (no key of the office editor signed it).");
        return holds;
    }

    private async Task<WopiDiscovery> DiscoveryAsync(bool refresh, CancellationToken ct)
    {
        var settings = options.CurrentValue.Office;
        var from = Address(settings);
        if (!refresh && Fresh(settings, from) is { } fresh) return fresh;
        await _gate.WaitAsync(ct);
        try
        {
            if (!refresh && Fresh(settings, from) is { } again) return again;
            using var response = await _http.GetAsync(new Uri(new Uri(from.TrimEnd('/') + "/"), "hosting/discovery"), ct);
            response.EnsureSuccessStatusCode();
            var discovery = WopiDiscovery.Parse(await response.Content.ReadAsStringAsync(ct));
            if (discovery.Current is null && settings.VerifyProof)
                logger.LogWarning("The office editor's discovery has no proof key; WOPI calls will be refused while Storage:Office:VerifyProof is on.");
            _cached = (discovery, clock.GetUtcNow(), from);
            return discovery;
        }
        finally
        {
            _gate.Release();
        }
    }

    private WopiDiscovery? Fresh(OfficeSettings settings, string from) =>
        _cached is { } c && c.From == from && clock.GetUtcNow() - c.At < settings.DiscoveryLifetime ? c.Discovery : null;

    private static string Address(OfficeSettings settings)
    {
        var address = string.IsNullOrWhiteSpace(settings.InternalUrl) ? settings.Url : settings.InternalUrl;
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Set Storage:Office:Url (and Storage:Office:InternalUrl when the replicas reach the editor elsewhere) to an http or https address.");
        return uri.AbsoluteUri;
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
