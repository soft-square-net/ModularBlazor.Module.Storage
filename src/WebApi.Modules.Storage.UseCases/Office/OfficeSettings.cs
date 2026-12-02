namespace soft.square.net.WebApi.Modules.Storage.UseCases.Office;

/// <summary>
/// The office editor (section "Storage:Office"): an engine that speaks WOPI (Collabora Online first) opens the tenant's
/// documents in the browser and reads them back through Storage's WOPI endpoints. Off until <see cref="Url"/> is set.
/// </summary>
public sealed class OfficeSettings
{
    /// <summary>The engine: "collabora" (the only one so far; OnlyOffice can plug in behind <see cref="IOfficeEngine"/>).</summary>
    public string Engine { get; set; } = "collabora";

    /// <summary>
    /// The editor's address as browsers reach it, e.g. <c>https://office.example.com</c> (Collabora's server_name). Empty:
    /// the editor is off, and office files open as downloads, as before.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// The editor's address as the module's replicas reach it, for discovery (and, later, conversion), e.g.
    /// <c>http://collabora:9980</c>. Empty: <see cref="Url"/>.
    /// </summary>
    public string? InternalUrl { get; set; }

    /// <summary>
    /// The address the editor calls Storage back at (what stands in front of <c>/api/storage</c>), e.g.
    /// <c>http://gateway</c>: it goes into WOPISrc, and the editor's allow-list (Collabora's aliasgroup1) must name it.
    /// One internal address for every tenant, never a tenant's own host name. Empty: the host of the request.
    /// </summary>
    public string? WopiBaseUrl { get; set; }

    /// <summary>How long an editing session's access token works (the editor needs it for the whole session).</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(10);

    /// <summary>How long the engine's discovery (its actions per extension and its proof keys) is kept before it is read again.</summary>
    public TimeSpan DiscoveryLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Check the engine's signature (X-WOPI-Proof) on every WOPI call, so only the editor can use a token. Turn off only
    /// for an engine that publishes no proof key.
    /// </summary>
    public bool VerifyProof { get; set; } = true;

    /// <summary>How old a signed WOPI call may be (its X-WOPI-TimeStamp).</summary>
    public TimeSpan ProofMaxAge { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>The largest document the editor may save (PutFile, Save As); larger saves are refused with 413.</summary>
    public long MaxFileSize { get; set; } = 100L * 1024 * 1024;

    public bool Enabled => !string.IsNullOrWhiteSpace(Url);
}
