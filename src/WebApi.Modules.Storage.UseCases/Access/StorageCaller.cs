using soft.square.net.WebApi.Modules.Storage.Core.GroupAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Access;

/// <summary>
/// The caller of the current request as Storage sees them (scoped): their id, whether they administer Storage, and
/// their rights on an item. Also builds the principal of another user, for the Security dialog's "effective access".
/// </summary>
public sealed class StorageCaller(IAccessScopes access, IReadRepository<StorageGroup> groups, TimeProvider clock)
{
    private bool? _isAdmin;
    private PrincipalMatcher? _matcher;

    public DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>The caller's <c>sub</c>. Every endpoint but signed download links requires a signed-in caller.</summary>
    public string UserId => access.UserId ?? throw new StorageAccessDeniedException("Sign in first.");

    public async Task<bool> IsAdminAsync(CancellationToken ct) =>
        _isAdmin ??= await access.HasPermissionAsync(StoragePermissions.Admin, ct);

    /// <summary>Whether the caller holds a platform permission (in the tenant).</summary>
    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct) => access.HasPermissionAsync(permission, ct);

    /// <summary>
    /// Whether the caller manages files' lifecycle (holds, tiers) without opening them: <c>storage.lifecycle</c>, or a
    /// Storage admin. Such callers skip the access lists for these operations only.
    /// </summary>
    public async Task<bool> ManagesLifecycleAsync(CancellationToken ct) =>
        await IsAdminAsync(ct) || await access.HasPermissionAsync(StoragePermissions.Lifecycle, ct);

    /// <summary>
    /// Whether the caller holds <c>storage.archive-read</c> (or administers Storage): it reads one file's properties, link and
    /// export ticket by id, with no entry on its access list, and nothing else.
    /// </summary>
    public async Task<bool> ReadsForArchiveAsync(CancellationToken ct) =>
        await IsAdminAsync(ct) || await access.HasPermissionAsync(StoragePermissions.ArchiveRead, ct);

    /// <summary>
    /// Whether the caller holds <c>storage.archive-write</c> (or administers Storage). The right opens the central archive's intake
    /// inside collections only (see <see cref="InCollection"/>): the handlers that honour it check the item's chain.
    /// </summary>
    public async Task<bool> WritesForArchiveAsync(CancellationToken ct) =>
        await IsAdminAsync(ct) || await access.HasPermissionAsync(StoragePermissions.ArchiveWrite, ct);

    /// <summary>Whether the item, or a folder above it, is a collection: the only part of the tree <c>storage.archive-write</c> reaches.</summary>
    public static bool InCollection(IReadOnlyList<Item> chain) => chain.Any(i => i.Role == FolderRole.Collection);

    /// <summary>The caller's rights on the last item of <paramref name="chain"/> (full control for Storage admins).</summary>
    public async Task<StorageRights> RightsAsync(IReadOnlyList<Item> chain, CancellationToken ct)
    {
        if (await IsAdminAsync(ct)) return StorageRights.FullControl;
        var matcher = await MatcherAsync(ct);
        await matcher.PrepareAsync(chain, ct);
        return AccessEvaluator.Evaluate(chain, matcher);
    }

    /// <summary>
    /// Another member's rights on the last item of <paramref name="chain"/> right now, as the Security dialog's
    /// "effective access" computes them (full control for Storage admins); <see cref="StorageRights.None"/> when they may not
    /// use Storage at all. For callers that act for a user without their token (the office editor's WOPI calls).
    /// </summary>
    public async Task<StorageRights> RightsOfAsync(string userId, IReadOnlyList<Item> chain, CancellationToken ct)
    {
        var tenantWide = new[] { AccessScope.Tenant };
        if (await access.UserHasPermissionAsync(userId, StoragePermissions.Admin, tenantWide, ct)) return StorageRights.FullControl;
        if (!await access.UserHasPermissionAsync(userId, StoragePermissions.Access, tenantWide, ct)) return StorageRights.None;
        var matcher = await MatcherForAsync(userId, ct);
        await matcher.PrepareAsync(chain, ct);
        return AccessEvaluator.Evaluate(chain, matcher);
    }

    /// <summary>The caller as a principal.</summary>
    public async Task<PrincipalMatcher> MatcherAsync(CancellationToken ct) =>
        _matcher ??= new PrincipalMatcher(UserId, await GroupIdsAsync(UserId, ct),
            (permission, scope, token) => access.HasPermissionAsync(permission, [scope], token));

    /// <summary>Another member as a principal (effective access): their groups and their grants right now.</summary>
    public async Task<PrincipalMatcher> MatcherForAsync(string userId, CancellationToken ct) =>
        new(userId, await GroupIdsAsync(userId, ct),
            (permission, scope, token) => access.UserHasPermissionAsync(userId, permission, [scope], token));

    private async Task<IReadOnlySet<string>> GroupIdsAsync(string userId, CancellationToken ct) =>
        (await groups.ListAsync(new GroupsOfUserSpec(userId), ct)).Select(g => g.Id.ToString("D")).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Thrown when there is no signed-in caller; the endpoints answer 403.</summary>
public sealed class StorageAccessDeniedException(string message) : Exception(message);
