using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

/// <summary>The rules of the archive plumbing: hashes, folder placements, collections and imports.</summary>
public class ArchivePlumbingRules
{
    private static readonly string Hash = new('a', 64);
    private static readonly string Other = new('b', 64);

    [Fact]
    public void ABlobKeepsTheHashItWasWrittenWithAndNeverTakesAnother()
    {
        var blob = Blob.Create("t/acme/2026/12/x", "", 10, Now, sha256: Hash);
        blob.Sha256.ShouldBe(Hash.ToUpperInvariant());
        blob.HashedAt.ShouldBe(Now);

        blob.Hashed(Hash, Now.AddDays(1)); // the same value again changes nothing
        blob.HashedAt.ShouldBe(Now);
        Should.Throw<DomainException>(() => blob.Hashed(Other, Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void AHashIsSixtyFourHexDigits(string bad) => Should.Throw<DomainException>(() => Blob.NormalizeHash(bad));

    [Fact]
    public void FixityFailureIsRememberedUntilAPassClearsIt()
    {
        var blob = Blob.Create("t/acme/2026/12/x", "", 10, Now, sha256: Hash);
        blob.FixityBroken.ShouldBeFalse();
        blob.FixityFailed("the bytes changed", Now);
        blob.FixityBroken.ShouldBeTrue();
        blob.FixityPassed(Now.AddDays(1));
        blob.FixityBroken.ShouldBeFalse();
        blob.FixityCheckedAt.ShouldBe(Now.AddDays(1));
    }

    [Fact]
    public void AFolderPlacementNeedsAConnectionAndABucketAndCleansThePrefix()
    {
        var folder = Guid.NewGuid();
        var placement = FolderPlacement.Create(folder, "archive", "vault", " \\2026//", "ana", Now);
        placement.Prefix.ShouldBe("2026/");
        Should.Throw<DomainException>(() => FolderPlacement.Create(folder, "archive", null, null, "ana", Now));
        Should.Throw<DomainException>(() => FolderPlacement.Create(folder, "", "vault", null, "ana", Now));
        Should.Throw<DomainException>(() => FolderPlacement.Create(folder, "archive", "vault", "a/../b", "ana", Now));
        FolderPlacement.Create(folder, "local", null, null, "ana", Now).Connection.ShouldBe("local"); // the disk needs no bucket
        Should.Throw<DomainException>(() => placement.SetTier(StorageTier.Hot, "archive", "vault", null, "ana", Now));
    }

    [Fact]
    public void ACollectionIsAFolderUnderTheRootOrAnotherCollectionOnly()
    {
        var root = Root();
        var collection = Core_CreateCollection(root);
        collection.Role.ShouldBe(FolderRole.Collection);
        Item.CreateCollection(collection, "Sub", "ana", Now).Role.ShouldBe(FolderRole.Collection);
        Item.CreateFolder(collection, "Plain", "ana", Now).Role.ShouldBe(FolderRole.Normal);
        Should.Throw<DomainException>(() => Item.CreateCollection(File(root, "a.txt"), "x", "ana", Now));
    }

    private static Item Core_CreateCollection(Item parent) => Item.CreateCollection(parent, "Archive", "ana", Now);

    [Fact]
    public void AnImportEndsOnceAndGivesUpAfterItsAttempts()
    {
        var job = Start();
        job.Status.ShouldBe(ImportStatus.Pending);
        for (var i = 1; i <= ImportJob.MaxAttempts; i++)
        {
            job.Began(Now);
            job.Retry("the store is down", Now);
        }
        job.Status.ShouldBe(ImportStatus.Failed);
        job.Ticket.ShouldBeNull(); // the ticket is not kept
        Should.Throw<DomainException>(() => job.Began(Now));

        var done = Start();
        done.Began(Now);
        done.Complete(Guid.NewGuid(), ImportMode.Streamed, Now);
        (done.Status, done.Ticket).ShouldBe((ImportStatus.Completed, null));
    }

    private static ImportJob Start() => ImportJob.Start(Guid.NewGuid(), "ticket", "globex", Guid.NewGuid(), 1, "a.pdf", "application/pdf", 10, Hash, Guid.NewGuid(),
        NameConflict.KeepBoth, null, "ana", Now);
}

/// <summary>The SSRF guard of the link in an export ticket.</summary>
public class TicketUrlRulesTests
{
    private static readonly string[] Allowed = ["minio.internal:9000", "files.example.com", "*.amazonaws.com"];

    [Theory]
    [InlineData("http://minio.internal:9000/b/k?sig=1", true)]
    [InlineData("https://files.example.com/b/k", true)]
    [InlineData("https://files.example.com:8443/b/k", false)] // a port that was not named
    [InlineData("http://minio.internal/b/k", false)] // the scheme's port, not 9000
    [InlineData("https://bucket.s3.eu-west-1.amazonaws.com/k", true)]
    [InlineData("https://amazonaws.com/k", false)] // a wildcard never matches the bare suffix
    [InlineData("https://evilamazonaws.com/k", false)]
    [InlineData("https://bucket.amazonaws.com.evil.test/k", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("http://127.0.0.1:9000/", false)]
    [InlineData("ftp://files.example.com/k", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("https://user:pass@files.example.com/k", false)]
    public void OnlyConfiguredEndpointsAreUsed(string url, bool allowed) =>
        TicketUrlRules.Decide(new Uri(url), Allowed).Allowed.ShouldBe(allowed);

    [Fact]
    public void OnlyNamedHostsAreTrustedToBePrivate()
    {
        TicketUrlRules.Decide(new Uri("http://minio.internal:9000/k"), Allowed).Trusted.ShouldBeTrue();
        TicketUrlRules.Decide(new Uri("https://b.s3.amazonaws.com/k"), Allowed).Trusted.ShouldBeFalse(); // wildcard: must resolve to public addresses
    }

    [Fact]
    public void AWildcardNeverMatchesAnAddressLiteral() =>
        TicketUrlRules.Decide(new Uri("http://10.0.0.1/k"), ["*.0.0.1"]).Allowed.ShouldBeFalse();

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("2001:4860:4860::8888", true)]
    public void PublicAddresses(string address, bool isPublic) => TicketUrlRules.IsPublicAddress(System.Net.IPAddress.Parse(address)).ShouldBe(isPublic);

    [Theory]
    [InlineData("http://minio:9000", false, "minio:9000")]
    [InlineData("https://s3.example.com/", false, "s3.example.com")]
    [InlineData("", true, "*.amazonaws.com")]
    [InlineData("", false, null)]
    [InlineData("not a url", true, null)]
    public void AConnectionsEndpointAsAnEntry(string url, bool aws, string? entry) => TicketUrlRules.EntryOf(url, aws).ShouldBe(entry);
}
