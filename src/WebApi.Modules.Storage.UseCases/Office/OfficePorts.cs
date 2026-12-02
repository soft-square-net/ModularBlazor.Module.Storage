namespace soft.square.net.WebApi.Modules.Storage.UseCases.Office;

/// <summary>
/// What a WOPI access token stands for: one editing session of one user on one file of one tenant. The rights are not
/// in it: every WOPI call evaluates the file's access list for <see cref="UserId"/> again, so a change of rights applies
/// at once. <see cref="HostOrigin"/> is the page that frames the editor (the editor posts its messages only there).
/// </summary>
public sealed record OfficeTicket(string TenantId, Guid ItemId, string UserId, string UserName, string SessionId, string? HostOrigin);

/// <summary>
/// WOPI access tokens and addresses. Implemented in Web with ASP.NET Core Data Protection (time-limited; the replicas
/// share the keys), like the signed download links.
/// </summary>
public interface IOfficeTickets
{
    string Protect(OfficeTicket ticket, TimeSpan lifetime);

    /// <summary>The ticket, or null when the token is forged or expired.</summary>
    OfficeTicket? Unprotect(string token);

    /// <summary>The file's WOPI address (WOPISrc): <c>{WopiBaseUrl}/api/storage/wopi/{tenant}/files/{id}</c>.</summary>
    Uri WopiSource(string tenantId, Guid itemId);
}

/// <summary>An engine action for one extension (from its discovery): "edit", "view", ... and the page that runs it.</summary>
public sealed record OfficeAction(string Name, string Extension, string UrlSource);

/// <summary>A signed WOPI request as the engine sent it, for <see cref="IOfficeEngine.VerifyProofAsync"/>.</summary>
public sealed record WopiProof(string AccessToken, string Url, long Timestamp, string? Proof, string? ProofOld);

/// <summary>
/// An office engine that speaks WOPI (Collabora Online; OnlyOffice later). Reads the engine's discovery
/// (<c>/hosting/discovery</c>): which extensions it opens, with which page, and its proof keys.
/// </summary>
public interface IOfficeEngine
{
    /// <summary>The extensions (lower case, no dot) the engine opens, and whether it can edit each.</summary>
    Task<IReadOnlyDictionary<string, bool>> ExtensionsAsync(CancellationToken ct);

    /// <summary>The action to open a file with this extension: <paramref name="preferred"/> when the engine has it, else its default. Null: not supported.</summary>
    Task<OfficeAction?> ActionAsync(string extension, string preferred, CancellationToken ct);

    /// <summary>Whether the request was signed by the engine (current or previous key, as WOPI defines).</summary>
    Task<bool> VerifyProofAsync(WopiProof proof, CancellationToken ct);
}
