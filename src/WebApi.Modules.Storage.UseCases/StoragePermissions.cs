namespace soft.square.net.WebApi.Modules.Storage.UseCases;

/// <summary>
/// The Storage module's platform permissions. They only open the door: what someone may do with a folder or file is
/// decided by its access control list (NTFS-style, see <c>AccessEvaluator</c>). <see cref="Admin"/> bypasses the lists.
/// </summary>
public static class StoragePermissions
{
    /// <summary>Use Storage at all: the home folder and whatever the access lists allow.</summary>
    public const string Access = "storage.access";

    /// <summary>Full control of every folder and file of the tenant, groups, and (later) connections, quotas and the recycle bin.</summary>
    public const string Admin = "storage.admin";

    /// <summary>Read the event feed (GET /events): for workflow services (Elsa), which react to files without opening them.</summary>
    public const string Events = "storage.events";

    /// <summary>
    /// Place and release holds, and move files between tiers: for the services of other modules (Content pins the files
    /// of published posts, Archiving keeps its snapshots and moves old media), which never open the files themselves.
    /// </summary>
    public const string Lifecycle = "storage.lifecycle";

    /// <summary>Release legal holds (placing one needs <see cref="Lifecycle"/> or <see cref="Admin"/>).</summary>
    public const string LegalHolds = "storage.legal-holds";

    /// <summary>
    /// Withdraw (take down) a file or one version, and reinstate it: no access list is read. Reinstating a legal
    /// withdrawal also needs <see cref="LegalHolds"/> (or <see cref="Admin"/>).
    /// </summary>
    public const string Withdraw = "storage.withdraw";

    /// <summary>
    /// Make, change and remove the tenant's own blob connections (the keys of a bucket on Amazon S3, MinIO or another S3 server),
    /// test them, create buckets and attach them as the tenant's placement. The keys can be entered and replaced, never read.
    /// Never held while acting as another user.
    /// </summary>
    public const string Connections = "storage.connections";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Access, "Use Storage: your home folder, and the folders and files their access lists open to you."),
        new(Admin, "Administer Storage: full control of every folder and file, regardless of their access lists, and Storage groups."),
        new(Events, "Read Storage's event feed (what was created, changed, moved, deleted or scanned, with names but no content): for workflow services."),
        new(Lifecycle, "Place and release holds on files and move files between storage tiers: for the services of other modules (Content, Archiving)."),
        new(LegalHolds, "Release legal holds on files, reinstate files withdrawn for legal reasons and read the notes of legal withdrawals."),
        new(Withdraw, "Withdraw (take down) a file or one of its versions so it is never served again, and reinstate it (a legal withdrawal also needs storage.legal-holds)."),
        new(Connections, "Manage the tenant's own storage connections: enter or replace the keys of an S3 bucket (never shown again), test it, create buckets and attach them. Not while acting as someone.")
        {
            BlockedWhileActing = true
        }
    ];
}
