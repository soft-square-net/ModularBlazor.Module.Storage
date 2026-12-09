using soft.square.net.ModularBlazor.Abstractions;

// Default settings of this module: read by the WebApi's client-modules core module when the file is uploaded.
// Open to every signed-in user: what each one may see and change is decided by the Storage API (storage.access, then
// the folders' access lists), and the explorer shows its answer. The API is tenant-bound: sign in to a tenant.
[assembly: ClientModule(Name = "Files", Layout = "default", RoutePrefixes = new[] { "files" },
    Dependencies = new[] { "WebApi.Modules.Storage.Client" }, Styles = new[] { "storage.css" })]

// Its entry in the main menu, with an icon (a Lucide name the shell's sprite carries).
[assembly: MenuLink("files", "Files", "files", Icon = "folder", Order = 45)]

// The admin pages, in the menu only for who may use them (the API checks for itself).
[assembly: MenuLink("storage-admin", "Storage connections", "files/storage-admin", Icon = "server", Order = 46,
    Permissions = new[] { "platform.modules.manage" })]
[assembly: MenuLink("storage-connections", "My storage connections", "files/storage-connections", Icon = "server", Order = 48,
    Permissions = new[] { "storage.connections" })]
[assembly: MenuLink("storage-location", "Storage location", "files/storage-location", Icon = "folder", Order = 47,
    Permissions = new[] { "storage.admin" })]
[assembly: MenuLink("storage-quotas", "Storage quotas", "files/storage-quotas", Icon = "folder", Order = 49,
    Permissions = new[] { "storage.quota.manage", "storage.admin" })]
[assembly: MenuLink("storage-restores", "Restore requests", "files/storage-restores", Icon = "folder", Order = 50)]
[assembly: MenuLink("storage-costs", "Storage costs", "files/storage-costs", Icon = "folder", Order = 51,
    Permissions = new[] { "storage.lifecycle", "storage.admin" })]
