// Storage playground: a small platform with this repo's module in it, for local development. Two loops:
//
//   dev (default, launch profile "dev"): the WebApi loads the module, and its client parts, straight from their build
//     output (Modules:Local and ClientModules:Local, Development only). Change code, rebuild, restart the "webapi"
//     resource in the dashboard (or F5 again): the new build is installed and active, with no packing or uploading.
//   install (launch profile "install"): the platform starts without the module, as in production. Every build zips
//     the module to playground/out/storage.zip; upload it on the client's Host Modules page (http://localhost:5070,
//     sign in as the dev platform admin) and activate it.
//
//   postgres ─► identity (5090)    tenant store + tenant databases + identity database, one server
//            └► webapi (5080)  ◄── blzwebclient (5070)
//   minio (9000, console 9001) ─┘  blobs (S3)
//   collabora (9980) ◄── the client frames the office editor; it calls the WebApi's WOPI endpoints back
//
// Blobs go to MinIO, bucket "storage" (connection "minio"; the console's user is "playground", the password is the
// generated parameter "minio-password" in the dashboard). Playground:Blobs=local keeps them on the local disk instead,
// in playground/.data/blobs, which is also where files written before phase 2 stay.
// Office documents open in Collabora Online (CODE) on port 9980; Playground:Office=off leaves it out.
// The platform's projects build from the ModularBlazor.Platform checkout next to this repo (Storage.Playground.csproj).
// It uses the same ports as the platform's Hybird lab, so stop the lab first. Data stays in the Docker volumes
// "storage-playground-data" and "storage-playground-minio", and in playground/.data.

using System.Reflection;

var builder = DistributedApplication.CreateBuilder(args);

var mode = (builder.Configuration["Playground:Mode"] ?? "dev").Trim().ToLowerInvariant();
if (mode is not ("dev" or "install"))
    throw new InvalidOperationException($"Playground:Mode '{mode}' is not supported: use dev or install.");
var blobs = (builder.Configuration["Playground:Blobs"] ?? "minio").Trim().ToLowerInvariant();
if (blobs is not ("minio" or "local"))
    throw new InvalidOperationException($"Playground:Blobs '{blobs}' is not supported: use minio or local.");
var office = (builder.Configuration["Playground:Office"] ?? "collabora").Trim().ToLowerInvariant();
if (office is not ("collabora" or "off"))
    throw new InvalidOperationException($"Playground:Office '{office}' is not supported: use collabora or off.");

// Fixed by the platform: the identity service registers the client's callbacks on 5070 and the client calls the API on 5080.
const int IdentityPort = 5090;
const int WebApiPort = 5080;
const int ClientPort = 5070;
const string Issuer = "http://localhost:5090/";
const string ClientOrigin = "http://localhost:5070";

// One PostgreSQL server, named like the lab's ("tenant-data"): the tenant store, the identity database and the tenants'
// databases. Create a tenant on it with POST /api/tenancy/tenants {"id":"acme","databaseServer":"tenant-data"}.
var tenantData = builder.AddPostgres("tenant-data")
    .WithDataVolume("storage-playground-data")
    .WithPgAdmin();
var tenantStore = tenantData.AddDatabase("TenantStore", databaseName: "PlaygroundTenants");
var identityDb = tenantData.AddDatabase("identity-db", databaseName: "identity");

// Development settings of the identity service: dev accounts (admin@modular.local, ...) and the dev client secrets.
var identity = builder.AddProject<Projects.WebApi_Identity_Server>("identity", launchProfileName: null)
    .WithHttpEndpoint(port: IdentityPort)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Identity__Issuer", Issuer)
    .WithReference(identityDb, connectionName: "identity").WaitFor(identityDb)
    .WithHttpHealthCheck("/health");

var data = Metadata("PlaygroundData");
var catalog = Path.Combine(data, mode == "dev" ? "modules" : "modules-install");
var clientCatalog = Path.Combine(data, mode == "dev" ? "client-modules" : "client-modules-install");
var webApi = builder.AddProject<Projects.WebApi>("webapi", launchProfileName: null)
    .WithHttpEndpoint(port: WebApiPort)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Modules__Pool", "playground")
    .WithEnvironment("Modules__Role", "Api")
    .WithEnvironment("Modules__Path", catalog)
    .WithEnvironment("Modules__Settings__client-modules__ClientModules__Path", clientCatalog)
    // The module's local disk provider (a host override of the module's setting Storage:Local:Root).
    .WithEnvironment("Modules__Settings__storage__Storage__Local__Root", Path.Combine(data, "blobs"))
    .WithReference(tenantStore).WaitFor(tenantStore)
    .WithEnvironment("DatabaseServers__TenantStore__Provider", "PostgreSql")
    .WithReference(tenantData)
    .WithEnvironment("DatabaseServers__tenant-data__Provider", "PostgreSql")
    .WithEnvironment("Auth__Authority", Issuer)
    .WithEnvironment("Auth__Audience", "modular-webapi")
    .WithEnvironment("Cors__AllowedOrigins__0", ClientOrigin)
    // Development only (Access:DevGrants): the module's permissions for the dev accounts of tenant acme, written as
    // ordinary grants (source "dev") the first time each one calls the API there. acme-admin administers Storage;
    // editor@modular.local is a plain Storage user, so the access lists can be tried with two people.
    .WithEnvironment("Access__DevGrants__0__Tenant", "acme")
    .WithEnvironment("Access__DevGrants__0__Email", "acme-admin@modular.local")
    .WithEnvironment("Access__DevGrants__0__Permissions__0", "storage.*")
    .WithEnvironment("Access__DevGrants__1__Tenant", "acme")
    .WithEnvironment("Access__DevGrants__1__Email", "editor@modular.local")
    .WithEnvironment("Access__DevGrants__1__Permissions__0", "storage.access")
    .WaitFor(identity)
    .WithHttpHealthCheck("/health");
if (blobs == "minio")
{
    // S3 for the module's S3 store. Presigned download links point at http://localhost:9000, which the browser reaches.
    const string MinioUser = "playground";
    var minioPassword = ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, "minio-password", special: false);
    var minio = builder.AddContainer("minio", "minio/minio", "RELEASE.2025-09-07T16-13-09Z")
        .WithArgs("server", "/data", "--console-address", ":9001")
        .WithEnvironment("MINIO_ROOT_USER", MinioUser)
        .WithEnvironment("MINIO_ROOT_PASSWORD", minioPassword)
        .WithHttpEndpoint(port: 9000, targetPort: 9000, name: "api")
        .WithHttpEndpoint(port: 9001, targetPort: 9001, name: "console")
        .WithVolume("storage-playground-minio", "/data")
        .WithHttpHealthCheck("/minio/health/live", endpointName: "api");

    // Host overrides of the module's settings: the connection (its secret never reaches the catalog record) and the
    // default placement of every tenant's new files.
    const string Storage = "Modules__Settings__storage__Storage__";
    webApi.WithEnvironment(Storage + "Connections__minio__Kind", "S3")
        .WithEnvironment(Storage + "Connections__minio__ServiceUrl", minio.GetEndpoint("api"))
        .WithEnvironment(Storage + "Connections__minio__AccessKey", MinioUser)
        .WithEnvironment(Storage + "Connections__minio__SecretKey", minioPassword)
        .WithEnvironment(Storage + "Connections__minio__ForcePathStyle", "true")
        .WithEnvironment(Storage + "Connections__minio__CreateBucket", "true")
        .WithEnvironment(Storage + "Default__Connection", "minio")
        .WithEnvironment(Storage + "Default__Bucket", "storage")
        .WaitFor(minio);
}

if (office == "collabora")
{
    // The office editor: Collabora Online (CODE, the development build) on http://localhost:9980. The browser loads the
    // editor from there; the WebApi (a process on this machine) reads its discovery there; Collabora (a container) calls
    // the WebApi's WOPI endpoints back at host.docker.internal:5080, the only WOPI host it accepts (aliasgroup1).
    // Only the client (5070) may frame it. The first start pulls the image (about 1 GB).
    const string OfficeUrl = "http://localhost:9980";
    const string WopiBase = "http://host.docker.internal:5080";
    // The CODE image has no WOPI proof key: without one Collabora signs nothing, its discovery has no <proof-key>, and
    // the WebApi refuses every WOPI call (Storage:Office:VerifyProof is on). Give it a key of its own, made once and
    // kept in playground/.data, so the proof check runs here as it does in production.
    var proofKey = Path.Combine(builder.AppHostDirectory, ".data", "collabora", "proof_key");
    if (!File.Exists(proofKey))
    {
        Directory.CreateDirectory(Path.GetDirectoryName(proofKey)!);
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        File.WriteAllText(proofKey, rsa.ExportRSAPrivateKeyPem()); // PKCS#1 PEM, as coolconfig generate-proof-key makes
    }
    builder.AddContainer("collabora", "collabora/code", "26.04.5.2.1")
        .WithBindMount(proofKey, "/etc/coolwsd/proof_key", isReadOnly: true)
        .WithHttpEndpoint(port: 9980, targetPort: 9980, name: "http")
        .WithEnvironment("aliasgroup1", WopiBase)
        .WithEnvironment("server_name", "localhost:9980")
        .WithEnvironment("dictionaries", "ar en_US en_GB")
        .WithEnvironment("extra_params", $"--o:ssl.enable=false --o:ssl.termination=false --o:net.frame_ancestors={ClientOrigin} --o:welcome.enable=false")
        // Collabora's sandbox needs MKNOD; host.docker.internal also resolves on Linux engines.
        .WithContainerRuntimeArgs("--cap-add", "MKNOD", "--add-host", "host.docker.internal:host-gateway")
        .WithHttpHealthCheck("/hosting/discovery", endpointName: "http");

    const string Office = "Modules__Settings__storage__Storage__Office__";
    webApi.WithEnvironment(Office + "Url", OfficeUrl)
        .WithEnvironment(Office + "InternalUrl", OfficeUrl)
        .WithEnvironment(Office + "WopiBaseUrl", WopiBase);
}

if (mode == "dev")
{
    const string ClientLocal = "Modules__Settings__client-modules__ClientModules__Local__";
    webApi.WithEnvironment("Modules__Local__storage", Metadata("ModuleOutput"))
        .WithEnvironment(ClientLocal + "WebApi.Modules.Storage.Client", Metadata("ApiClientOutput"))
        .WithEnvironment(ClientLocal + "Module.Storage", Metadata("UiOutput"))
        .WithEnvironment(ClientLocal + "Module.Storage.Shares", Metadata("SharesOutput"));
}

builder.AddProject<Projects.ModularBlazor_BlzWebClient>("blzwebclient", launchProfileName: null)
    .WithHttpEndpoint(port: ClientPort)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WaitFor(identity)
    .WaitFor(webApi);

if (mode == "install")
    Console.WriteLine($"Install loop: upload {Metadata("ModulePackage")} on {ClientOrigin}/host-modules, then activate it.");

builder.Build().Run();

// Paths the project file computes (AssemblyMetadata in Storage.Playground.csproj).
static string Metadata(string key) =>
    Assembly.GetEntryAssembly()!.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == key).Value!;
