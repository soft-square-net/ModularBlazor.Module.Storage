using System.Security.Cryptography;
using Mediator;
using Microsoft.Extensions.Logging.Abstractions;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Buckets;

/// <summary>A tenant's own connections: keys go in write-only, are kept through the vault, and come out of nothing.</summary>
public sealed class ConnectionHandlers
{
    // Placeholders only. Nothing here is a real key.
    private const string Access = "EXAMPLEACCESSKEY0001";
    private const string Secret = "example-secret-key-DO-NOT-USE";

    private readonly HandlerFixture _f = new(me: "mona");
    private readonly IBucketAdmin _admin = Substitute.For<IBucketAdmin>();
    private readonly IConnectionCache _cache = Substitute.For<IConnectionCache>();
    private readonly ISecretVault _vault = Substitute.For<ISecretVault>();
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly List<object> _added = [];
    private static CancellationToken Ct => HandlerFixture.Ct;

    public ConnectionHandlers()
    {
        _f.Store.When(s => s.Add(Arg.Any<object>())).Do(call => _added.Add(call.Arg<object>()));
        _vault.StoreAsync(Arg.Any<SecretScope>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => "dp:CIPHERTEXT-" + call.ArgAt<string>(1).Length);
        _admin.ConnectionsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<ConnectionDto>>(
        [
            new ConnectionDto("archive-hot", "S3", "http://minio:9000", null, null, true, "••••0001", true, false, null, null) { Source = "Tenant" },
            new ConnectionDto("aws-role", "S3", null, "eu-west-1", null, false, null, false, false, null, null) { Source = "Tenant" }
        ]));
        _sender.Send(Arg.Any<GetPlacementQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Result<PlacementDto>>(new PlacementDto("acme", "archive-hot", "S3", null, null, null, 0, 0, [], null)));
    }

    private BucketAudit Audit => new(_f.Scopes, NullLoggerFactory.Instance);

    private static CreateConnectionCommand MinIo(string name = "archive-hot", CredentialMode mode = CredentialMode.Keys, string? secret = Secret) =>
        new(name, ConnectionProvider.MinIO, "http://minio:9000", null, true, null, null, mode, Access, secret, null, null);

    private CreateConnectionHandler Create(bool withVault = true) =>
        new(_f.Store, _admin, _f.Tenant, Audit, _f.Clock, _cache, withVault ? _vault : null);

    private static ConnectionSetting Existing(Guid? id = null, string by = "mona", DateTimeOffset? at = null)
    {
        var c = ConnectionSetting.Create("archive-hot", ConnectionProvider.MinIO, "http://minio:9000", null, true, null, null, CredentialMode.Keys, Access, null, null,
            by, at ?? Tree.Now);
        c.SetKeys(Access, "dp:OLD", rotation: false, by, at ?? Tree.Now);
        return c;
    }

    // --- the domain ---

    [Theory]
    [InlineData("a", false)]
    [InlineData("local", false)]
    [InlineData("Has_Caps", false)]
    [InlineData("-lead", false)]
    [InlineData("archive|hot", false)]
    [InlineData("archive-hot", true)]
    [InlineData("s3", true)]
    public void ANameIsLowerCaseLettersDigitsAndHyphens(string name, bool ok) => (ConnectionSetting.NameProblem(name) is null).ShouldBe(ok);

    [Fact]
    public void ModesKeepOnlyWhatTheyNeed()
    {
        var now = Tree.Now;
        var role = ConnectionSetting.Create("aws-role", ConnectionProvider.AwsS3, null, "eu-west-1", false, null, null, CredentialMode.AssumeRole, "AKIAIGNORED",
            "arn:aws:iam::123456789012:role/archive-writer", "ext-1", "root", now);
        role.AccessKey.ShouldBeNull();
        role.HasSecret.ShouldBeFalse();
        (role.RoleArn, role.ExternalId).ShouldBe(("arn:aws:iam::123456789012:role/archive-writer", "ext-1"));

        var host = ConnectionSetting.Create("aws-host", ConnectionProvider.AwsS3, null, null, false, null, null, CredentialMode.HostIdentity, Access, "arn:x", "e", "root", now);
        (host.AccessKey, host.RoleArn, host.ExternalId).ShouldBe((null, null, null));

        var keys = Existing();
        keys.Apply(ConnectionProvider.MinIO, "http://minio:9000", null, true, null, null, CredentialMode.Keys, keys.AccessKey, null, null, "root", now);
        keys.HasSecret.ShouldBeTrue();
        keys.Apply(ConnectionProvider.AwsS3, null, null, false, null, null, CredentialMode.HostIdentity, null, null, null, "root", now);
        keys.HasSecret.ShouldBeFalse(); // leaving Keys drops the stored secret
    }

    [Fact]
    public void BadSettingsAreRefused()
    {
        var now = Tree.Now;
        Should.Throw<DomainException>(() => ConnectionSetting.Create("x1", ConnectionProvider.MinIO, null, null, false, null, null, CredentialMode.Keys, Access, null, null, "r", now)); // MinIO needs an endpoint
        Should.Throw<DomainException>(() => ConnectionSetting.Create("x1", ConnectionProvider.MinIO, "ftp://h", null, false, null, null, CredentialMode.Keys, Access, null, null, "r", now));
        Should.Throw<DomainException>(() => ConnectionSetting.Create("x1", ConnectionProvider.MinIO, "http://u:p@h", null, false, null, null, CredentialMode.Keys, Access, null, null, "r", now)); // no password in a URL
        Should.Throw<DomainException>(() => ConnectionSetting.Create("x1", ConnectionProvider.MinIO, "http://h", null, false, null, "GLACIER", CredentialMode.Keys, Access, null, null, "r", now));
        Should.Throw<DomainException>(() => ConnectionSetting.Create("x1", ConnectionProvider.AwsS3, null, null, false, null, null, CredentialMode.AssumeRole, null, "not-an-arn", null, "r", now));
        Should.Throw<DomainException>(() => ConnectionSetting.Create("x1", ConnectionProvider.MinIO, "http://h", null, false, null, null, CredentialMode.HostIdentity, null, null, null, "r", now));
        Should.Throw<DomainException>(() => ConnectionSetting.Create("x1", ConnectionProvider.AwsS3, null, null, false, null, null, CredentialMode.Keys, null, null, null, "r", now)); // keys need a key id
    }

    // --- creating ---

    [Fact]
    public async Task CreatingKeepsTheSecretThroughTheVaultOnly()
    {
        var result = await Create().Handle(MinIo(), Ct);
        result.IsSuccess.ShouldBeTrue();

        var saved = _added.OfType<ConnectionSetting>().Single();
        saved.SecretRef.ShouldBe("dp:CIPHERTEXT-" + Secret.Length);
        saved.SecretRef.ShouldNotContain(Secret);
        saved.AccessKey.ShouldBe(Access);
        await _vault.Received(1).StoreAsync(Arg.Is<SecretScope>(s => s.Purpose == "soft.square.net.Storage.ConnectionSecrets.v1" && s.TenantId == "acme" && s.Subject == saved.Id.ToString("N")),
            Secret, Arg.Any<CancellationToken>());
        _cache.Received(1).Invalidate("acme");
        await _f.Store.Received(1).SaveAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NothingSavedOrLoggedCarriesTheSecret()
    {
        await Create().Handle(MinIo(), Ct);
        foreach (var thing in _added)
        {
            var text = thing is StorageEvent e ? $"{e.Type} {e.Name} {e.Detail} {e.By}" : System.Text.Json.JsonSerializer.Serialize(thing, thing.GetType());
            text.ShouldNotContain(Secret);
        }
        var event0 = _added.OfType<StorageEvent>().Single();
        event0.Type.ShouldBe(StorageEventTypes.ConnectionCreated);
        event0.Detail.ShouldBe("MinIO, Keys");
        MinIo().ToString().ShouldNotContain(Secret);
        new RotateConnectionKeysCommand("a", Access, Secret, null).ToString().ShouldNotContain(Secret);
        new BucketCreateOptions(AdminAccessKey: Access, AdminSecretKey: Secret).ToString().ShouldNotContain(Secret);
    }

    [Fact]
    public async Task KeysNeedASecretAndAVault()
    {
        (await Create().Handle(MinIo(secret: ""), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await Create(withVault: false).Handle(MinIo(), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        _added.ShouldBeEmpty();
        await _vault.DidNotReceiveWithAnyArgs().StoreAsync(default!, default!, default);
    }

    [Fact]
    public async Task ARoleNeedsNoSecretAndNoVault()
    {
        var command = new CreateConnectionCommand("aws-role", ConnectionProvider.AwsS3, null, "eu-west-1", false, null, null, CredentialMode.AssumeRole, null, null,
            "arn:aws:iam::123456789012:role/archive-writer", "ext-1");
        (await Create(withVault: false).Handle(command, Ct)).IsSuccess.ShouldBeTrue();
        _added.OfType<ConnectionSetting>().Single().HasSecret.ShouldBeFalse();
    }

    [Fact]
    public async Task ANameIsUniquePerTenant()
    {
        _f.Store.ConnectionSettingAsync("archive-hot", Arg.Any<CancellationToken>()).Returns(Existing());
        (await Create().Handle(MinIo(), Ct)).Status.ShouldBe(ResultStatus.Conflict);
        (await Create().Handle(MinIo("local"), Ct)).Status.ShouldBe(ResultStatus.Invalid);
    }

    [Fact]
    public async Task ConnectionsNeedATenant()
    {
        _f.Tenant.TenantId.Returns((string?)null);
        (await Create().Handle(MinIo(), Ct)).Status.ShouldBe(ResultStatus.Invalid);
    }

    // --- replacing the keys ---

    private RotateConnectionKeysHandler Rotate() => new(_f.Store, _admin, _f.Tenant, Audit, _f.Clock, _cache, _vault);

    [Fact]
    public async Task NewKeysThatDoNotWorkReplaceNothing()
    {
        var setting = Existing();
        _f.Store.ConnectionSettingAsync("archive-hot", Arg.Any<CancellationToken>()).Returns(setting);
        _admin.ProbeKeysAsync("archive-hot", "NEWACCESSKEY00002", "new-secret-key-9", "archive", Arg.Any<CancellationToken>()).Returns(Result<ConnectionProbeDto>.Success(
            new ConnectionProbeDto("archive-hot", "archive", false, 5, [new ProbeStepDto("put-object", "failed", "AccessDenied: [hidden]")])));

        var result = await Rotate().Handle(new RotateConnectionKeysCommand("archive-hot", "NEWACCESSKEY00002", "new-secret-key-9", "archive"), Ct);

        result.Status.ShouldBe(ResultStatus.Invalid);
        result.ValidationErrors.Single().ErrorMessage.ShouldContain("nothing was replaced");
        setting.SecretRef.ShouldBe("dp:OLD");
        setting.AccessKey.ShouldBe(Access);
        setting.RotatedAt.ShouldBeNull();
        await _vault.DidNotReceiveWithAnyArgs().StoreAsync(default!, default!, default);
        _cache.DidNotReceiveWithAnyArgs().Invalidate(default!);
    }

    [Fact]
    public async Task NewKeysThatWorkReplaceTheOldOnesAtOnce()
    {
        var setting = Existing();
        var oldVersion = setting.KeyVersion;
        _f.Store.ConnectionSettingAsync("archive-hot", Arg.Any<CancellationToken>()).Returns(setting);
        _admin.ProbeKeysAsync("archive-hot", "NEWACCESSKEY00002", "new-secret-key-9", "archive", Arg.Any<CancellationToken>()).Returns(Result<ConnectionProbeDto>.Success(
            new ConnectionProbeDto("archive-hot", "archive", true, 5, [new ProbeStepDto("put-object", "ok", null)])));

        var result = await Rotate().Handle(new RotateConnectionKeysCommand("archive-hot", "NEWACCESSKEY00002", "new-secret-key-9", "archive"), Ct);

        result.IsSuccess.ShouldBeTrue();
        setting.AccessKey.ShouldBe("NEWACCESSKEY00002");
        setting.SecretRef.ShouldBe("dp:CIPHERTEXT-" + "new-secret-key-9".Length);
        setting.RotatedAt.ShouldBe(_f.Clock.GetUtcNow());
        setting.KeyVersion.ShouldBe(oldVersion + 1);
        await _vault.Received(1).DeleteAsync(Arg.Any<SecretScope>(), "dp:OLD", Arg.Any<CancellationToken>());
        _cache.Received(1).Invalidate("acme");
        var change = _added.OfType<StorageEvent>().Single();
        change.Type.ShouldBe(StorageEventTypes.ConnectionRotated);
        (change.Detail ?? "").ShouldNotContain("NEWACCESSKEY00002"); // the access key is masked in the feed too
        (change.Detail ?? "").ShouldNotContain("new-secret-key-9");
    }

    [Fact]
    public async Task OnlyAKeysConnectionHasKeysToReplace()
    {
        var role = ConnectionSetting.Create("aws-role", ConnectionProvider.AwsS3, null, null, false, null, null, CredentialMode.HostIdentity, null, null, null, "root", Tree.Now);
        _f.Store.ConnectionSettingAsync("aws-role", Arg.Any<CancellationToken>()).Returns(role);
        (await Rotate().Handle(new RotateConnectionKeysCommand("aws-role", Access, Secret, null), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await Rotate().Handle(new RotateConnectionKeysCommand("nope", Access, Secret, null), Ct)).Status.ShouldBe(ResultStatus.NotFound);
    }

    // --- changing and removing ---

    [Fact]
    public async Task LeavingKeysForgetsTheStoredSecret()
    {
        var setting = Existing();
        _f.Store.ConnectionSettingAsync("archive-hot", Arg.Any<CancellationToken>()).Returns(setting);
        var handler = new UpdateConnectionHandler(_f.Store, _admin, _f.Tenant, Audit, _f.Clock, _cache, _vault);

        (await handler.Handle(new UpdateConnectionCommand("archive-hot", ConnectionProvider.AwsS3, null, "eu-west-1", false, null, null, CredentialMode.HostIdentity, null, null), Ct)).IsSuccess.ShouldBeTrue();

        setting.HasSecret.ShouldBeFalse();
        await _vault.Received(1).DeleteAsync(Arg.Any<SecretScope>(), "dp:OLD", Arg.Any<CancellationToken>());
        (await handler.Handle(new UpdateConnectionCommand("archive-hot", ConnectionProvider.AwsS3, null, "eu-west-1", false, null, null, CredentialMode.Keys, null, null), Ct))
            .Status.ShouldBe(ResultStatus.Invalid); // keys come with a new connection or a replacement, not an edit
    }

    [Fact]
    public async Task AConnectionInUseIsNotRemoved()
    {
        var setting = Existing();
        _f.Store.ConnectionSettingAsync("archive-hot", Arg.Any<CancellationToken>()).Returns(setting);
        var handler = new DeleteConnectionHandler(_f.Store, _f.Tenant, Audit, _f.Clock, _cache, _vault);

        var own = PlacementSetting.Create("root", Tree.Now);
        own.Set("archive-hot", "bucket", null, null, "root", Tree.Now);
        _f.Store.PlacementSettingAsync(Arg.Any<CancellationToken>()).Returns(own);
        (await handler.Handle(new DeleteConnectionCommand("archive-hot"), Ct)).Status.ShouldBe(ResultStatus.Conflict);

        own.Set(null, null, null, null, "root", Tree.Now);
        _f.Store.AnythingAtConnectionAsync("archive-hot", Arg.Any<CancellationToken>()).Returns(true);
        (await handler.Handle(new DeleteConnectionCommand("archive-hot"), Ct)).Status.ShouldBe(ResultStatus.Conflict);

        _f.Store.AnythingAtConnectionAsync("archive-hot", Arg.Any<CancellationToken>()).Returns(false);
        (await handler.Handle(new DeleteConnectionCommand("archive-hot"), Ct)).IsSuccess.ShouldBeTrue();
        _f.Store.Received().Remove(setting);
        await _vault.Received(1).DeleteAsync(Arg.Any<SecretScope>(), "dp:OLD", Arg.Any<CancellationToken>());
    }

    // --- attaching ---

    [Fact]
    public async Task AttachingAColdTierKeepsTheOtherSettings()
    {
        _admin.ExistsAsync("archive-hot", "archive-cool", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        var own = PlacementSetting.Create("root", Tree.Now);
        own.Set("archive-hot", "archive-hot-bucket", null, 7, "root", Tree.Now);
        _f.Store.PlacementSettingAsync(Arg.Any<CancellationToken>()).Returns(own);
        var handler = new AttachConnectionHandler(_f.Store, _admin, _f.Tenant, Audit, _f.Clock, _sender, _f.Stores);

        (await handler.Handle(new AttachConnectionCommand(StorageTier.Cool, "ARCHIVE-HOT", "archive-cool", "c/"), Ct)).IsSuccess.ShouldBeTrue();

        (own.Connection, own.Bucket, own.Quota).ShouldBe(("archive-hot", "archive-hot-bucket", 7L));
        (own.CoolConnection, own.CoolBucket, own.CoolPrefix).ShouldBe(("archive-hot", "archive-cool", "c/"));
        _added.OfType<StorageEvent>().Single().Type.ShouldBe(StorageEventTypes.PlacementChanged);

        // Detach: no connection, and the row goes when nothing else is set.
        await handler.Handle(new AttachConnectionCommand(StorageTier.Cool, null, null, null), Ct);
        own.HasTiers.ShouldBeFalse();
    }

    [Fact]
    public async Task AttachingNeedsABucketThatExists()
    {
        var handler = new AttachConnectionHandler(_f.Store, _admin, _f.Tenant, Audit, _f.Clock, _sender, _f.Stores);
        (await handler.Handle(new AttachConnectionCommand(StorageTier.Hot, "archive-hot", null, null), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        _admin.ExistsAsync("archive-hot", "nope-bucket", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        (await handler.Handle(new AttachConnectionCommand(StorageTier.Hot, "archive-hot", "nope-bucket", null), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        (await handler.Handle(new AttachConnectionCommand(StorageTier.Hot, "missing", "nope-bucket", null), Ct)).Status.ShouldBe(ResultStatus.Invalid);
        _added.ShouldBeEmpty();
    }

    // --- bucket options ---

    [Fact]
    public void BucketOptionsAreChecked()
    {
        new BucketCreateOptions().Problem().ShouldBeNull();
        new BucketCreateOptions(ObjectLock: true, ObjectLockDays: 30).Problem().ShouldBeNull();
        new BucketCreateOptions(ObjectLockDays: 30).Problem().ShouldNotBeNull();           // retention needs the lock
        new BucketCreateOptions(ObjectLock: true, ObjectLockDays: 0).Problem().ShouldNotBeNull();
        new BucketCreateOptions(KmsKeyId: "key").Problem().ShouldNotBeNull();               // a KMS key needs KMS
        new BucketCreateOptions(AdminAccessKey: Access).Problem().ShouldNotBeNull();        // both halves or none
        new BucketCreateOptions(Tags: Enumerable.Range(0, 11).ToDictionary(i => $"k{i}", _ => "v")).Problem().ShouldNotBeNull();
    }

    // --- redaction ---

    [Fact]
    public void RedactionTakesKeysAndSignaturesOutOfText()
    {
        SecretRedactor.Redact($"The key {Access} with {Secret} failed", Access, Secret).ShouldBe($"The key {SecretRedactor.Mask} with {SecretRedactor.Mask} failed");
        SecretRedactor.Redact("The AWS Access Key Id AKIAABCDEFGHIJKLMNOP does not exist").ShouldNotContain("AKIAABCDEFGHIJKLMNOP");
        SecretRedactor.Redact("X-Amz-Signature=0123456789abcdef&other=1").ShouldNotContain("0123456789abcdef");
        SecretRedactor.Redact("Authorization: AWS4-HMAC-SHA256 Credential=x").ShouldNotContain("AWS4-HMAC-SHA256");
        SecretRedactor.Redact("secret_access_key = 'abc123XYZ'").ShouldNotContain("abc123XYZ");
        SecretRedactor.Redact("Nothing to hide here.", "ab").ShouldBe("Nothing to hide here."); // too short a "secret" is not replaced everywhere
        SecretRedactor.Redact(null).ShouldBe("");
    }

    [Fact]
    public void AnUnreadableSecretIsAnExceptionNotAValue()
    {
        _vault.RevealAsync(Arg.Any<SecretScope>(), "dp:OLD", Arg.Any<CancellationToken>()).Returns<Task<string>>(_ => throw new CryptographicException("key ring changed"));
        Should.Throw<CryptographicException>(async () => await _vault.RevealAsync(new SecretScope("p", "t"), "dp:OLD", Ct));
    }
}
