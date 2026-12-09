using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>
/// A tenant's own connections: how they are stored (ciphertext only), found (the tenant's own over the host's, one tenant never
/// sees another's), and tried against a real S3 server (<see cref="MinioServer"/>). Keys here are placeholders.
/// </summary>
public sealed class TenantConnectionTests(MinioServer minio) : IClassFixture<MinioServer>, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private const string Secret = "example-secret-key-DO-NOT-USE";
    private const string Access = "EXAMPLEACCESSKEY0001";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly StorageDatabase _database = new();

    public void Dispose() => _database.Dispose();

    /// <summary>Protects like the platform's vault does, in spirit: scope-bound, and not the plain text. Test only.</summary>
    private sealed class FakeVault : ISecretVault
    {
        public bool KeyRingLost { get; set; }

        public Task<string> StoreAsync(SecretScope scope, string secret, CancellationToken ct) =>
            Task.FromResult("ct:" + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{scope.Purpose}|{scope.TenantId}|{scope.Subject}|{Reverse(secret)}")));

        public Task<string> RevealAsync(SecretScope scope, string reference, CancellationToken ct)
        {
            if (KeyRingLost) throw new CryptographicException("The key was not found in the key ring. Detail: " + reference);
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(reference["ct:".Length..])).Split('|');
            if (parts[0] != scope.Purpose || parts[1] != scope.TenantId || parts[2] != scope.Subject) throw new CryptographicException("Wrong scope.");
            return Task.FromResult(Reverse(parts[3]));
        }

        public Task DeleteAsync(SecretScope scope, string reference, CancellationToken ct) => Task.CompletedTask;

        private static string Reverse(string text) => new(text.Reverse().ToArray());
    }

    private sealed class FakeSource(string? tenantId, params TenantConnection[] connections) : ITenantConnectionSource
    {
        public string? TenantId => tenantId;
        public TenantConnection? Find(string name) => connections.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        public Task<TenantConnection?> FindAsync(string name, CancellationToken ct) => Task.FromResult(Find(name));
        public Task<IReadOnlyList<TenantConnection>> AllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TenantConnection>>(connections);
    }

    private static TenantConnection Own(string name, string url, string access = Access, string secret = Secret, DateTimeOffset? at = null)
    {
        var setting = ConnectionSetting.Create(name, ConnectionProvider.MinIO, url, null, true, null, null, CredentialMode.Keys, access, null, null, "mona", at ?? Now);
        setting.SetKeys(access, "ct:ref", rotation: false, "mona", at ?? Now);
        return new TenantConnection(name, setting.Id, setting, TenantConnectionReader.Options(setting, secret), null, setting.Stamp);
    }

    private static BlobConnectionsOptions Host(string url, string name = "archive-hot")
    {
        var host = new BlobConnectionsOptions();
        host.Connections[name] = new BlobConnectionOptions { ServiceUrl = url, AccessKey = "HOSTKEY", SecretKey = "host-secret", ForcePathStyle = true };
        return host;
    }

    // --- stored, found ---

    [Fact]
    public async Task OnlyCiphertextIsStored()
    {
        var vault = new FakeVault();
        var setting = ConnectionSetting.Create("archive-hot", ConnectionProvider.MinIO, "http://minio:9000", null, true, null, null, CredentialMode.Keys, Access, null, null, "mona", Now);
        setting.SetKeys(Access, await vault.StoreAsync(ConnectionSecrets.ScopeOf("acme", setting.Id), Secret, Ct), rotation: false, "mona", Now);
        await using (var db = _database.For("acme"))
        {
            new StorageStore(db).Add(setting);
            await db.SaveChangesAsync(Ct);
        }

        await using var read = _database.For("acme");
        var loaded = (await new StorageStore(read).ConnectionSettingAsync("ARCHIVE-hot", Ct))!;
        loaded.HasSecret.ShouldBeTrue();
        foreach (var property in read.Entry(loaded).Properties) (property.CurrentValue?.ToString() ?? "").ShouldNotContain(Secret);
        (loaded.AccessKey, loaded.Mode, loaded.Provider, loaded.ForcePathStyle).ShouldBe((Access, CredentialMode.Keys, ConnectionProvider.MinIO, true));
    }

    [Fact]
    public async Task ANameIsUniquePerTenantInTheDatabase()
    {
        await using var db = _database.For("acme");
        var store = new StorageStore(db);
        store.Add(Own("archive-hot", "http://a:9000").Setting);
        store.Add(Own("archive-hot", "http://b:9000").Setting);
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task TheReaderUnprotectsTheKeyForUseAndOnlyForThisTenant()
    {
        var vault = new FakeVault();
        var setting = ConnectionSetting.Create("archive-hot", ConnectionProvider.MinIO, "http://minio:9000", null, true, null, null, CredentialMode.Keys, Access, null, null, "mona", Now);
        setting.SetKeys(Access, await vault.StoreAsync(ConnectionSecrets.ScopeOf("acme", setting.Id), Secret, Ct), rotation: false, "mona", Now);
        await using (var db = _database.For("acme"))
        {
            new StorageStore(db).Add(setting);
            await db.SaveChangesAsync(Ct);
        }
        var cache = new TenantConnectionCache(TimeProvider.System);

        await using var acme = _database.For("acme");
        var reader = new TenantConnectionReader(() => new StorageStore(acme), new TenantOf("acme"), cache, NullLoggerFactory.Instance, vault);
        var found = (await reader.FindAsync("archive-hot", Ct))!;
        found.Problem.ShouldBeNull();
        (found.Options!.AccessKey, found.Options.SecretKey, found.Options.ServiceUrl).ShouldBe((Access, Secret, "http://minio:9000"));
        reader.Find("ARCHIVE-HOT").ShouldNotBeNull(); // the synchronous path the stores use

        await using var other = _database.For("other");
        var strangers = new TenantConnectionReader(() => new StorageStore(other), new TenantOf("other"), cache, NullLoggerFactory.Instance, vault);
        (await strangers.FindAsync("archive-hot", Ct)).ShouldBeNull();
        (await strangers.AllAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ALostKeyRingIsAProblemNotAnException()
    {
        var vault = new FakeVault();
        var setting = ConnectionSetting.Create("archive-hot", ConnectionProvider.MinIO, "http://minio:9000", null, true, null, null, CredentialMode.Keys, Access, null, null, "mona", Now);
        setting.SetKeys(Access, await vault.StoreAsync(ConnectionSecrets.ScopeOf("acme", setting.Id), Secret, Ct), rotation: false, "mona", Now);
        await using (var db = _database.For("acme"))
        {
            new StorageStore(db).Add(setting);
            await db.SaveChangesAsync(Ct);
        }
        vault.KeyRingLost = true;

        await using var acme = _database.For("acme");
        var reader = new TenantConnectionReader(() => new StorageStore(acme), new TenantOf("acme"), new TenantConnectionCache(TimeProvider.System), NullLoggerFactory.Instance, vault);
        var found = (await reader.FindAsync("archive-hot", Ct))!;
        found.Options.ShouldBeNull();
        found.Problem.ShouldContain("enter its keys again");
        found.Problem.ShouldNotContain("ct:");
        (await new BucketAdmin(Options.Create(new LocalBlobOptions()), Options.Create(new BlobConnectionsOptions()), reader).ConnectionsAsync(Ct))
            .Single(c => c.Name == "archive-hot").HasSecretKey.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => new BlobStores(Options.Create(new LocalBlobOptions()), Options.Create(new BlobConnectionsOptions())).Get("archive-hot|b|", reader))
            .Message.ShouldContain("enter its keys again");
    }

    private sealed class TenantOf(string id) : ITenantContext
    {
        public TenantInfo? Tenant { get; } = new(id, id, TenantStatus.Active, [], "", "");
        public string? ResolvedBy => "test";
    }

    private sealed class NoTenant : ITenantContext
    {
        public TenantInfo? Tenant => null;
        public string? ResolvedBy => null;
    }

    [Fact]
    public async Task WithoutATenantThereAreNoConnectionsAndTheStoreIsNeverMade()
    {
        // The anonymous signed link (/links/{token}) runs without a tenant, and the tenant's database context cannot be made then.
        var reader = new TenantConnectionReader(() => throw new InvalidOperationException("This operation needs a tenant."), new NoTenant(),
            new TenantConnectionCache(TimeProvider.System), NullLoggerFactory.Instance);

        reader.Find("archive-hot").ShouldBeNull();
        (await reader.FindAsync("archive-hot", Ct)).ShouldBeNull();
        (await reader.AllAsync(Ct)).ShouldBeEmpty();
    }

    // --- the resolver ---

    [Fact]
    public void TheTenantsOwnConnectionWinsOverTheHostsOfTheSameName()
    {
        using var stores = new BlobStores(Options.Create(new LocalBlobOptions()), Options.Create(Host("http://host-minio:9000")));
        var acme = new FakeSource("acme", Own("archive-hot", "http://tenant-minio:9000"));

        var hostStore = stores.Get("archive-hot|b|");
        var own = stores.Get("archive-hot|b|", acme);
        var again = stores.Get("archive-hot|b|", acme);

        own.ShouldNotBeSameAs(hostStore);
        again.ShouldBeSameAs(own);                                  // cached for the tenant
        stores.Get("archive-hot|b|").ShouldBeSameAs(hostStore);     // another request, no own connection: the host's
        stores.Get("archive-hot|b|", new FakeSource("other")).ShouldBeSameAs(hostStore);
    }

    [Fact]
    public void OneTenantNeverGetsAnothersConnectionAndAChangeReplacesTheStore()
    {
        using var stores = new BlobStores(Options.Create(new LocalBlobOptions()), Options.Create(new BlobConnectionsOptions()));
        var a = new FakeSource("acme", Own("shared-name", "http://a:9000"));
        var b = new FakeSource("beta", Own("shared-name", "http://b:9000"));

        stores.Get("shared-name|x|", a).ShouldNotBeSameAs(stores.Get("shared-name|x|", b));
        Should.Throw<InvalidOperationException>(() => stores.Get("shared-name|x|")); // not configured for a request without it

        var before = stores.Get("shared-name|x|", a);
        var changed = new FakeSource("acme", Own("shared-name", "http://a:9000", access: "EXAMPLEACCESSKEY0002", secret: "another-secret", at: Now.AddMinutes(5)));
        stores.Get("shared-name|x|", changed).ShouldNotBeSameAs(before); // new keys, new client
    }

    // --- against a real server ---

    private static TenantConnection OnMinio(MinioServer server, string name = "archive-hot", string? secret = null) =>
        Own(name, server.Url!, server.AccessKey!, secret ?? server.SecretKey!);

    private BucketAdmin Admin(TenantConnection own) =>
        new(Options.Create(new LocalBlobOptions()), Options.Create(new BlobConnectionsOptions()), new FakeSource("acme", own));

    private static string NewBucket() => "bt-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task ProbesWhatTheConnectionWillReallyDo()
    {
        minio.Require();
        var admin = Admin(OnMinio(minio));
        var bucket = NewBucket();
        (await admin.CreateAsync("archive-hot", bucket, new BucketCreateOptions(Encryption: BucketEncryption.None), Ct)).IsSuccess.ShouldBeTrue();

        var probe = (await admin.ProbeAsync("archive-hot", bucket, Ct)).Value;
        probe.Ok.ShouldBeTrue(string.Join("; ", probe.Steps.Select(s => $"{s.Step}:{s.Status}:{s.Message}")));
        probe.Steps.Select(s => s.Step).ShouldBe(["head-bucket", "put-object", "get-object", "delete-object", "presign"]);
        probe.Steps.ShouldAllBe(s => s.Status == "ok");

        var listed = (await admin.ProbeAsync("archive-hot", null, Ct)).Value;
        listed.Ok.ShouldBeTrue();
        listed.Steps.Single().Step.ShouldBe("list-buckets");
    }

    [Fact]
    public async Task AMissingBucketStopsTheProbeAtTheFirstStep()
    {
        minio.Require();
        var probe = (await Admin(OnMinio(minio)).ProbeAsync("archive-hot", NewBucket(), Ct)).Value;
        probe.Ok.ShouldBeFalse();
        probe.Steps.Single().Step.ShouldBe("head-bucket");
        probe.Steps.Single().Message.ShouldContain("no such bucket");
    }

    [Fact]
    public async Task WrongKeysFailTheProbeWithoutEchoingThem()
    {
        minio.Require();
        var admin = Admin(OnMinio(minio, secret: "wrong-" + Secret));
        var probe = (await admin.ProbeAsync("archive-hot", null, Ct)).Value;
        probe.Ok.ShouldBeFalse();
        var text = string.Join(" ", probe.Steps.Select(s => s.Message));
        text.ShouldNotContain("wrong-" + Secret);
        text.ShouldNotContain(minio.AccessKey!);
    }

    [Fact]
    public async Task NewKeysAreTriedBeforeTheyAreKept()
    {
        minio.Require();
        var admin = Admin(OnMinio(minio));
        var bucket = NewBucket();
        await admin.CreateAsync("archive-hot", bucket, new BucketCreateOptions(Encryption: BucketEncryption.None), Ct);

        var good = (await admin.ProbeKeysAsync("archive-hot", minio.AccessKey!, minio.SecretKey!, bucket, Ct)).Value;
        good.Ok.ShouldBeTrue();

        var bad = (await admin.ProbeKeysAsync("archive-hot", minio.AccessKey!, "not-the-secret-key", bucket, Ct)).Value;
        bad.Ok.ShouldBeFalse();
        string.Join(" ", bad.Steps.Select(s => s.Message)).ShouldNotContain("not-the-secret-key");
    }

    [Fact]
    public async Task CreatesABucketWithItsOptions()
    {
        minio.Require();
        var admin = Admin(OnMinio(minio));
        var bucket = NewBucket();
        var options = new BucketCreateOptions(Encryption: BucketEncryption.None, Versioning: true,
            Tags: new Dictionary<string, string> { ["publication"] = "daily", ["cost-center"] = "archive" });

        var created = await admin.CreateAsync("archive-hot", bucket, options, Ct);

        created.IsSuccess.ShouldBeTrue(string.Join(";", created.Errors));
        var steps = created.Value.Steps.ToDictionary(s => s.Step, s => s.Status);
        steps["create-bucket"].ShouldBe("ok");
        steps["versioning"].ShouldBe("ok");
        steps["tags"].ShouldBe("ok");
        steps.ShouldContainKey("block-public-access"); // MinIO may not support it: it is reported, never dropped
        steps.ShouldNotContainKey("encryption");

        using var client = BlobStores.Client(OnMinio(minio).Options!, minio.Url);
        (await client.GetBucketVersioningAsync(bucket, Ct)).VersioningConfig.Status.Value.ShouldBe("Enabled");
        (await client.GetBucketTaggingAsync(new Amazon.S3.Model.GetBucketTaggingRequest { BucketName = bucket }, Ct)).TagSet.Select(t => t.Key).Order().ShouldBe(["cost-center", "publication"]);

        (await admin.CreateAsync("archive-hot", bucket, options, Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.Conflict);
    }

    [Fact]
    public async Task CreatesABucketWithObjectLock()
    {
        minio.Require();
        var admin = Admin(OnMinio(minio));
        var bucket = NewBucket();
        var created = await admin.CreateAsync("archive-hot", bucket, new BucketCreateOptions(Encryption: BucketEncryption.None, ObjectLock: true, ObjectLockDays: 1), Ct);

        created.IsSuccess.ShouldBeTrue(string.Join(";", created.Errors));
        var steps = created.Value.Steps.ToDictionary(s => s.Step, s => s.Status);
        steps["versioning"].ShouldBe("ok");
        steps["object-lock"].ShouldBe("ok");
        using var client = BlobStores.Client(OnMinio(minio).Options!, minio.Url);
        var lockConfig = await client.GetObjectLockConfigurationAsync(new Amazon.S3.Model.GetObjectLockConfigurationRequest { BucketName = bucket }, Ct);
        lockConfig.ObjectLockConfiguration.ObjectLockEnabled.Value.ShouldBe("Enabled");
        lockConfig.ObjectLockConfiguration.Rule.DefaultRetention.Days.ShouldBe(1);
        (lockConfig.ObjectLockConfiguration.Rule.DefaultRetention.Mode.Value).ShouldBe("GOVERNANCE");
    }

    [Fact]
    public async Task CreatesABucketWithTheDefaultEncryptionAndTellsWhatTheServerCannotDo()
    {
        minio.Require();
        var created = await Admin(OnMinio(minio)).CreateAsync("archive-hot", NewBucket(), new BucketCreateOptions(), Ct);
        created.IsSuccess.ShouldBeTrue(string.Join(";", created.Errors));
        // The bucket is made whatever the server says to each setting; each setting is reported, none is dropped.
        created.Value.Steps.Select(s => s.Step).ShouldBe(["create-bucket", "block-public-access", "encryption", "versioning"]);
        created.Value.Steps.ShouldAllBe(s => s.Status == "ok" || s.Status == "skipped" || s.Status == "failed");
        created.Value.Steps.Where(s => s.Status == "failed").ShouldAllBe(s => !string.IsNullOrEmpty(s.Message));
    }

    [Fact]
    public async Task WritesAndReadsThroughTheTenantsOwnConnection()
    {
        minio.Require();
        var own = OnMinio(minio);
        var bucket = NewBucket();
        await Admin(own).CreateAsync("archive-hot", bucket, new BucketCreateOptions(Encryption: BucketEncryption.None), Ct);

        using var stores = new BlobStores(Options.Create(new LocalBlobOptions()), Options.Create(new BlobConnectionsOptions()));
        var store = stores.Get($"archive-hot|{bucket}|c/", new FakeSource("acme", own));
        var key = $"t/acme/2026/12/{Guid.NewGuid():N}";
        var payload = "archive"u8.ToArray();
        var upload = await store.StartUploadAsync(key, "text/plain", Ct);
        var etag = await store.WritePartAsync(key, upload, 1, 0, new MemoryStream(payload), payload.Length, Ct);
        await store.CompleteUploadAsync(key, upload, [etag!], payload.Length, Ct);

        var content = await store.OpenAsync(key, Ct);
        content.ShouldNotBeNull();
        var read = new MemoryStream();
        await using (content.Stream) await content.Stream.CopyToAsync(read, Ct);
        read.ToArray().ShouldBe(payload);
    }

    [Fact]
    public async Task AFolderConnectionAndTheHostsStayAsTheyWere()
    {
        // The host's connections are listed as before, and a tenant's own are added with their source.
        var host = Host("http://host-minio:9000", "files");
        var admin = new BucketAdmin(Options.Create(new LocalBlobOptions()), Options.Create(host), new FakeSource("acme", Own("archive-hot", "http://tenant-minio:9000")));

        var list = await admin.ConnectionsAsync(Ct);

        list.Select(c => (c.Name, c.Source)).ShouldBe([("archive-hot", "Tenant"), ("files", "Host"), ("local", "Host")]);
        list.Single(c => c.Name == "files").CredentialMode.ShouldBe("Keys");
        var own = list.Single(c => c.Name == "archive-hot");
        (own.HasSecretKey, own.CredentialMode, own.Provider).ShouldBe((true, "Keys", "MinIO"));
        own.AccessKey.ShouldNotContain(Access[..8]);          // masked: the last four only
        own.AccessKey.ShouldEndWith(Access[^4..]);
        System.Text.Json.JsonSerializer.Serialize(list).ShouldNotContain(Secret);
    }
}
