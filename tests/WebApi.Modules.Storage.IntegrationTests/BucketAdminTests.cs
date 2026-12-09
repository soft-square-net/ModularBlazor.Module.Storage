using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>The bucket admin against a real S3 server (MinIO in Docker), and against a folder connection.</summary>
public sealed class BucketAdminTests(MinioServer minio) : IClassFixture<MinioServer>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "storage-bucket-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private BucketAdmin Admin(string? secret = null)
    {
        var connections = new BlobConnectionsOptions();
        connections.Connections["minio"] = new BlobConnectionOptions
        {
            ServiceUrl = minio.Url,
            AccessKey = minio.AccessKey,
            SecretKey = secret ?? minio.SecretKey,
            ForcePathStyle = true
        };
        connections.Connections["files"] = new BlobConnectionOptions { Kind = BlobConnectionKind.Local, Root = _folder };
        return new BucketAdmin(Options.Create(new LocalBlobOptions { Root = Path.Combine(_folder, "disk") }), Options.Create(connections));
    }

    private static string NewBucket() => "bt-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public void ListsConnectionsWithoutSecrets()
    {
        var list = Admin().Connections();
        list.Select(c => c.Name).ShouldBe(["local", "files", "minio"]);
        var s3 = list.Single(c => c.Name == "minio");
        s3.Kind.ShouldBe("S3");
        s3.HasSecretKey.ShouldBe(minio.SecretKey is { Length: > 0 });
        typeof(ConnectionDto).GetProperties().Select(p => p.Name).ShouldNotContain("SecretKey");
        list.Single(c => c.Name == "local").Kind.ShouldBe("Disk");
        list.Single(c => c.Name == "files").Kind.ShouldBe("Folder");
    }

    [Fact]
    public async Task TestsTheConnection()
    {
        minio.Require();
        var ok = await Admin().TestAsync("minio", Ct);
        ok.IsSuccess.ShouldBeTrue();
        ok.Value.Ok.ShouldBeTrue(ok.Value.Message);

        var refused = await Admin(secret: "not-the-secret").TestAsync("minio", Ct);
        refused.Value.Ok.ShouldBeFalse();
        refused.Value.Message.ShouldNotContain("not-the-secret");

        (await Admin().TestAsync("nope", Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.NotFound);
    }

    [Fact]
    public async Task CreatesListsAndDeletesAnEmptyBucket()
    {
        minio.Require();
        var admin = Admin();
        var bucket = NewBucket();
        (await admin.CreateAsync("minio", bucket, Ct)).IsSuccess.ShouldBeTrue();
        (await admin.CreateAsync("minio", bucket, Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.Conflict);
        (await admin.ExistsAsync("minio", bucket, Ct)).Value.ShouldBeTrue();
        (await admin.ListAsync("minio", Ct)).Value.Select(b => b.Name).ShouldContain(bucket);

        (await admin.DeleteAsync("minio", bucket, Ct)).IsSuccess.ShouldBeTrue();
        (await admin.ExistsAsync("minio", bucket, Ct)).Value.ShouldBeFalse();
        (await admin.DeleteAsync("minio", bucket, Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.NotFound);
    }

    [Fact]
    public async Task RefusesToDeleteABucketWithFiles()
    {
        minio.Require();
        var admin = Admin();
        var bucket = NewBucket();
        (await admin.CreateAsync("minio", bucket, Ct)).IsSuccess.ShouldBeTrue();
        var connections = new BlobConnectionsOptions();
        connections.Connections["minio"] = new BlobConnectionOptions { ServiceUrl = minio.Url, AccessKey = minio.AccessKey, SecretKey = minio.SecretKey, ForcePathStyle = true };
        using var stores = new BlobStores(Options.Create(new LocalBlobOptions()), Options.Create(connections));
        var key = $"t/acme/2026/12/{Guid.NewGuid():N}";
        var store = stores.Get($"minio|{bucket}|");
        var data = "kept"u8.ToArray();
        var upload = await store.StartUploadAsync(key, "text/plain", Ct);
        var part = await store.WritePartAsync(key, upload, 1, 0, new MemoryStream(data), data.Length, Ct);
        await store.CompleteUploadAsync(key, upload, [part!], data.Length, Ct);

        (await admin.DeleteAsync("minio", bucket, Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.Conflict);
        await store.DeleteAsync(key, Ct);
        (await admin.DeleteAsync("minio", bucket, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task SwitchesBetweenPrivateAndPublicRead()
    {
        minio.Require();
        var admin = Admin();
        var bucket = NewBucket();
        (await admin.CreateAsync("minio", bucket, Ct)).IsSuccess.ShouldBeTrue();
        var access = await admin.GetAccessAsync("minio", bucket, Ct);
        access.Value.Access.ShouldBe(BucketAccess.Private, access.Value.Policy);
        access.Value.Anonymous.ShouldBeFalse();

        (await admin.SetPublicReadAsync("minio", bucket, true, Ct)).IsSuccess.ShouldBeTrue();
        access = await admin.GetAccessAsync("minio", bucket, Ct);
        access.Value.Access.ShouldBe(BucketAccess.PublicRead, access.Value.Policy);
        access.Value.Anonymous.ShouldBeTrue();

        // Anyone reads an object now, without signing.
        var connections = new BlobConnectionsOptions();
        connections.Connections["minio"] = new BlobConnectionOptions { ServiceUrl = minio.Url, AccessKey = minio.AccessKey, SecretKey = minio.SecretKey, ForcePathStyle = true };
        using var stores = new BlobStores(Options.Create(new LocalBlobOptions()), Options.Create(connections));
        var key = $"t/acme/2026/12/{Guid.NewGuid():N}";
        var store = stores.Get($"minio|{bucket}|");
        var upload = await store.StartUploadAsync(key, "text/plain", Ct);
        var part = await store.WritePartAsync(key, upload, 1, 0, new MemoryStream("hi"u8.ToArray()), 2, Ct);
        await store.CompleteUploadAsync(key, upload, [part!], 2, Ct);
        using var http = new HttpClient();
        var url = $"{minio.Url!.TrimEnd('/')}/{bucket}/{key}";
        (await http.GetAsync(url, Ct)).IsSuccessStatusCode.ShouldBeTrue();

        (await admin.SetPublicReadAsync("minio", bucket, false, Ct)).IsSuccess.ShouldBeTrue();
        (await admin.GetAccessAsync("minio", bucket, Ct)).Value.Access.ShouldBe(BucketAccess.Private);
        (await http.GetAsync(url, Ct)).StatusCode.ShouldBe(System.Net.HttpStatusCode.Forbidden);

        await store.DeleteAsync(key, Ct);
        await admin.DeleteAsync("minio", bucket, Ct);
    }

    [Fact]
    public async Task SetsCorsOrSaysTheServerHasNone()
    {
        minio.Require();
        var admin = Admin();
        var bucket = NewBucket();
        (await admin.CreateAsync("minio", bucket, Ct)).IsSuccess.ShouldBeTrue();
        var before = (await admin.GetAccessAsync("minio", bucket, Ct)).Value;
        var set = await admin.SetCorsAsync("minio", bucket, ["http://localhost:5070"], Ct);
        // MinIO answers GET with "no CORS configuration" but refuses PUT with NotImplemented (it sets CORS server-wide).
        if (before.CorsSupported && set.Status != Ardalis.Result.ResultStatus.Invalid)
        {
            set.IsSuccess.ShouldBeTrue(string.Join("; ", set.Errors.Concat(set.ValidationErrors.Select(v => v.ErrorMessage))));
            (await admin.GetAccessAsync("minio", bucket, Ct)).Value.CorsOrigins.ShouldBe(["http://localhost:5070"]);
            (await admin.SetCorsAsync("minio", bucket, [], Ct)).IsSuccess.ShouldBeTrue();
            (await admin.GetAccessAsync("minio", bucket, Ct)).Value.CorsOrigins.ShouldBeEmpty();
        }
        else
        {
            // Said so, nothing thrown.
            set.Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
            set.ValidationErrors.Single().ErrorMessage.ShouldContain("NotImplemented");
        }
        await admin.DeleteAsync("minio", bucket, Ct);
    }

    [Fact]
    public async Task RefusesBadNamesBeforeCallingTheServer()
    {
        (await Admin().CreateAsync("minio", "Bad_Name", Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
        (await Admin().GetAccessAsync("local", "anything", Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
    }

    [Fact]
    public async Task AFolderConnectionHasSubfoldersForBuckets()
    {
        Directory.CreateDirectory(_folder);
        var admin = Admin();
        (await admin.TestAsync("files", Ct)).Value.Ok.ShouldBeTrue();
        (await admin.CreateAsync("files", "news", Ct)).IsSuccess.ShouldBeTrue();
        (await admin.ListAsync("files", Ct)).Value.Select(b => b.Name).ShouldBe(["news"]);
        File.WriteAllText(Path.Combine(_folder, "news", "x"), "x");
        (await admin.DeleteAsync("files", "news", Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.Conflict);
        File.Delete(Path.Combine(_folder, "news", "x"));
        (await admin.DeleteAsync("files", "news", Ct)).IsSuccess.ShouldBeTrue();
        (await admin.SetPublicReadAsync("files", "news", true, Ct)).Status.ShouldBe(Ardalis.Result.ResultStatus.Invalid);
    }
}

/// <summary>The bucket admin's pure helpers: no S3 server needed.</summary>
public sealed class BucketPolicyTests
{
    [Theory]
    [InlineData(null, BucketAccess.Private, false)]
    [InlineData("""{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"AWS":["*"]},"Action":["s3:GetObject"],"Resource":["arn:aws:s3:::news/*"]}]}""", BucketAccess.PublicRead, true)]
    [InlineData("""{"Statement":{"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::news/*"}}""", BucketAccess.PublicRead, true)]
    [InlineData("""{"Statement":[{"Effect":"Allow","Principal":"*","Action":["s3:GetObject","s3:ListBucket"],"Resource":["arn:aws:s3:::news/*","arn:aws:s3:::news"]}]}""", BucketAccess.Custom, true)]
    [InlineData("""{"Statement":[{"Effect":"Allow","Principal":{"AWS":["arn:aws:iam::1:root"]},"Action":"s3:*","Resource":"arn:aws:s3:::news/*"}]}""", BucketAccess.Custom, false)]
    [InlineData("not json", BucketAccess.Custom, false)]
    public void ClassifiesPolicies(string? policy, BucketAccess access, bool anonymous) =>
        BucketAdmin.Classify(policy, "news").ShouldBe((access, anonymous));

    [Fact]
    public void ThePublicReadPolicyIsClassifiedAsSuch() =>
        BucketAdmin.Classify(BucketAdmin.PublicReadPolicy("news"), "news").ShouldBe((BucketAccess.PublicRead, true));

    [Fact]
    public void AMissingPolicyIsNoPolicy()
    {
        BucketAdmin.PolicyText("""<?xml version="1.0" encoding="UTF-8"?><Error><Code>NoSuchBucketPolicy</Code></Error>""").ShouldBeNull();
        BucketAdmin.PolicyText(" ").ShouldBeNull();
        BucketAdmin.PolicyText("{}").ShouldBe("{}");
        Should.Throw<Amazon.S3.AmazonS3Exception>(() => BucketAdmin.PolicyText("<Error><Code>AccessDenied</Code></Error>"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("abc", "•••")]
    [InlineData("AKIAEXAMPLE1234", "••••••••1234")]
    public void MasksAccessKeys(string? key, string? masked) => BucketAdmin.Mask(key).ShouldBe(masked);
}
