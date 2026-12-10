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

    /// <summary>
    /// Read one file by its id and nothing else: its properties (<c>GET /items/{id}</c>), a download link and an export ticket. For a
    /// background service of another module (Archiving's service client in a publication), which is told which files to deposit
    /// and never browses. It does not list folders, write, delete, move, share, change access lists or settings, or reach another
    /// tenant; it is not <see cref="Lifecycle"/> (holds and tiers) and Lifecycle alone does not read.
    /// </summary>
    public const string ArchiveRead = "storage.archive-read";

    /// <summary>
    /// The central archive's intake, inside its collections only: make collections and read or set their quota, import files into a
    /// collection by ticket, ask for a Deep-tier file of a collection to be restored, and delete a file of a collection (a held file is
    /// still kept). For the service client of Archiving in the <c>archive</c> tenant, in place of <see cref="Admin"/>. It lists no
    /// folder, writes nowhere outside a collection, shares nothing, changes no access list or setting, and reads nothing by itself
    /// (reading one file by id is <see cref="ArchiveRead"/>); holds and tiers are <see cref="Lifecycle"/>.
    /// </summary>
    public const string ArchiveWrite = "storage.archive-write";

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

    /// <summary>
    /// Divide a unit's storage quota among its sub-units, set the unit's default user quota and its users' quotas, and
    /// bind folders to the unit. Granted on a unit (<c>unit:{id}</c>); a grant covers the units below it, and a manager can
    /// never give out more than their own unit's limit. Not while acting as another user.
    /// </summary>
    public const string QuotaManage = "storage.quota.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Access, "Use Storage: your home folder, and the folders and files their access lists open to you."),
        new(Admin, "Administer Storage: full control of every folder and file, regardless of their access lists, and Storage groups."),
        new(Events, "Read Storage's event feed (what was created, changed, moved, deleted or scanned, with names but no content): for workflow services."),
        new(Lifecycle, "Place and release holds on files and move files between storage tiers: for the services of other modules (Content, Archiving)."),
        new(ArchiveRead, "Read single files by id for the archive: a file's properties, a download link and an export ticket. No browsing, writing, deleting or sharing: for the service client of Archiving."),
        new(ArchiveWrite, "The central archive's intake, inside its collections only: make collections and set their quota, import files into a collection by ticket, ask for a file's restore and delete a file of a collection. No browsing, no writing outside collections, no sharing or settings: for the service client of Archiving in the archive tenant."),
        new(LegalHolds, "Release legal holds on files, reinstate files withdrawn for legal reasons and read the notes of legal withdrawals."),
        new(Withdraw, "Withdraw (take down) a file or one of its versions so it is never served again, and reinstate it (a legal withdrawal also needs storage.legal-holds)."),
        new(QuotaManage, "Manage storage quotas of a unit: divide its quota among its sub-units, set its users' quotas and bind folders to it. Granted on a unit; covers the units below it. Not while acting as someone.")
        {
            BlockedWhileActing = true
        },
        new(Connections, "Manage the tenant's own storage connections: enter or replace the keys of an S3 bucket (never shown again), test it, create buckets and attach them. Not while acting as someone.")
        {
            BlockedWhileActing = true
        }
    ];
}
