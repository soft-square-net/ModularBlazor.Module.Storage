namespace soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

/// <summary>What a module-signed download link opens: one blob of one tenant (in the store at <see cref="Location"/>), with the name and type to serve it as.</summary>
public sealed record DownloadTicket(string TenantId, string BlobKey, string FileName, string ContentType, bool Inline, string? Location = null);

/// <summary>
/// Module-signed download links for providers that cannot presign (the local disk): the ticket is signed into a token
/// that expires, so a browser can load a file (an &lt;img&gt;, a PDF viewer, a plain link) without the access token.
/// Implemented in Web with ASP.NET Core Data Protection, whose keys the replicas share.
/// </summary>
public interface IDownloadTickets
{
    /// <summary>
    /// The absolute URL of the module's anonymous download endpoint for this ticket: under
    /// <see cref="StorageOptions.PublicBaseUrl"/> when it is set, else on the host of the request.
    /// </summary>
    Uri Link(DownloadTicket ticket, TimeSpan lifetime);

    /// <summary>
    /// The same link as a path only (a relative URI, <c>/api/storage/links/{token}</c>), for a redirect: the client resolves
    /// it against the address it asked, so it never names the host this replica saw (behind a gateway, an internal one).
    /// </summary>
    Uri LinkPath(DownloadTicket ticket, TimeSpan lifetime);

    /// <summary>The ticket, or null when the token is forged or expired.</summary>
    DownloadTicket? Unprotect(string token);
}
