using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Office;

/// <summary>Opening a file in the office editor, and the WOPI calls the editor makes with the session's token.</summary>
public sealed class OfficeHandlers
{
    private static readonly Uri WopiSrc = new("http://gateway/api/storage/wopi/acme/files/x");

    private readonly HandlerFixture _f = new();
    private readonly IOfficeEngine _engine = Substitute.For<IOfficeEngine>();
    private readonly IOfficeTickets _tickets = Substitute.For<IOfficeTickets>();
    private readonly ICallerProfile _profile = Substitute.For<ICallerProfile>();
    private readonly StorageOptions _options = new() { Office = { Url = "https://office.example.com" } };
    private readonly Item _root;
    private readonly Item _file;

    public OfficeHandlers()
    {
        _root = _f.Put(Root(Allow(PrincipalKind.User, "ana", StorageRights.ReadAndExecute)));
        _file = _f.Put(File(_root, "report.docx"));
        _f.Scopes.UserHasPermissionAsync("ana", StoragePermissions.Access, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(true);
        _engine.ActionAsync("docx", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new OfficeAction("edit", "docx", "https://office.example.com/browser/1/cool.html?"));
        _tickets.WopiSource("acme", Arg.Any<Guid>()).Returns(WopiSrc);
        _tickets.Protect(Arg.Any<OfficeTicket>(), Arg.Any<TimeSpan>()).Returns("token-1");
        _profile.Name.Returns("Ana");
    }

    private ValueTask<Result<OfficeSessionDto>> OpenAsync(Guid id, string? origin = "https://app.example.com") =>
        new OpenOfficeSessionHandler(_f.Access, _f.Store, _engine, _tickets, _f.Tenant, _f.Caller, _profile, Options.Create(_options))
            .Handle(new OpenOfficeSessionCommand(id, origin, "ar"), HandlerFixture.Ct);

    private ValueTask<Result<WopiFileInfo>> CheckAsync(Guid id, string? token = "token-1") =>
        new CheckFileInfoHandler(new WopiAccess(_tickets, _f.Store, _f.Caller, _f.Tenant)).Handle(new CheckFileInfoQuery(id, token), HandlerFixture.Ct);

    [Fact]
    public async Task AReaderGetsAReadOnlySessionWithATokenForTheFile()
    {
        var result = await OpenAsync(_file.Id);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Mode.ShouldBe("view");
        result.Value.AccessToken.ShouldBe("token-1");
        result.Value.AccessTokenTtl.ShouldBe((Now + TimeSpan.FromHours(10)).ToUnixTimeMilliseconds());
        result.Value.EditorUrl.AbsoluteUri.ShouldStartWith("https://office.example.com/browser/1/cool.html?WOPISrc=");
        result.Value.EditorUrl.AbsoluteUri.ShouldEndWith("&lang=ar");
        _tickets.Received(1).Protect(Arg.Is<OfficeTicket>(t => t.TenantId == "acme" && t.ItemId == _file.Id && t.UserId == "ana"
            && t.UserName == "Ana" && t.HostOrigin == "https://app.example.com" && t.SessionId.Length == 32), TimeSpan.FromHours(10));
    }

    [Fact]
    public async Task SomeoneWhoCannotReadTheFileGetsNoSession()
    {
        var hidden = _f.Put(File(_f.Put(Root()), "secret.docx"));

        (await OpenAsync(hidden.Id)).Status.ShouldBe(ResultStatus.Forbidden);
        _tickets.DidNotReceiveWithAnyArgs().Protect(default!, default);
    }

    [Fact]
    public async Task AFileNotCheckedForVirusesYetDoesNotOpen()
    {
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([Blob.Create(_file.Versions.First().BlobKey, "", 10, Now, scan: true)]);

        (await OpenAsync(_file.Id)).Status.ShouldBe(ResultStatus.Conflict);
    }

    [Fact]
    public async Task AFileTheEditorCannotOpenIsRefused()
    {
        var notes = _f.Put(File(_root, "notes.txt"));

        (await OpenAsync(notes.Id)).Status.ShouldBe(ResultStatus.Invalid);
    }

    [Fact]
    public async Task WithoutAnEditorThereIsNoSession()
    {
        _options.Office.Url = "";

        (await OpenAsync(_file.Id)).Status.ShouldBe(ResultStatus.Unavailable);
    }

    [Fact]
    public async Task CheckFileInfoDescribesTheFileReadOnlyForTheTokensUser()
    {
        _tickets.Unprotect("token-1").Returns(new OfficeTicket("acme", _file.Id, "ana", "Ana", "s1", "https://app.example.com"));

        var result = await CheckAsync(_file.Id);

        result.IsSuccess.ShouldBeTrue();
        result.Value.BaseFileName.ShouldBe("report.docx");
        result.Value.Size.ShouldBe(10);
        result.Value.UserId.ShouldBe("ana");
        result.Value.UserFriendlyName.ShouldBe("Ana");
        result.Value.UserCanWrite.ShouldBeFalse();
        result.Value.ReadOnly.ShouldBeTrue();
        result.Value.PostMessageOrigin.ShouldBe("https://app.example.com");
        result.Value.Version.ShouldBe($"{_file.Id:N}-1-{Now.ToUnixTimeMilliseconds()}");
    }

    [Fact]
    public async Task ATokenOpensOnlyItsOwnFileInItsOwnTenant()
    {
        var other = _f.Put(File(_root, "other.docx"));
        _tickets.Unprotect("token-1").Returns(new OfficeTicket("acme", _file.Id, "ana", "Ana", "s1", null));
        _tickets.Unprotect("token-2").Returns(new OfficeTicket("globex", _file.Id, "ana", "Ana", "s2", null));

        (await CheckAsync(other.Id)).Status.ShouldBe(ResultStatus.Unauthorized);
        (await CheckAsync(_file.Id, "token-2")).Status.ShouldBe(ResultStatus.Unauthorized);
        (await CheckAsync(_file.Id, "forged")).Status.ShouldBe(ResultStatus.Unauthorized);
        (await CheckAsync(_file.Id, null)).Status.ShouldBe(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task RightsAreCheckedOnEveryCallNotOnlyWhenTheSessionOpened()
    {
        _tickets.Unprotect("token-1").Returns(new OfficeTicket("acme", _file.Id, "ana", "Ana", "s1", null));
        (await CheckAsync(_file.Id)).IsSuccess.ShouldBeTrue();

        Set(_file, inherits: false); // the file stops inheriting Ana's entry
        (await CheckAsync(_file.Id)).Status.ShouldBe(ResultStatus.NotFound);
    }

    [Fact]
    public async Task SomeoneWhoMayNoLongerUseStorageIsRefused()
    {
        _tickets.Unprotect("token-1").Returns(new OfficeTicket("acme", _file.Id, "ana", "Ana", "s1", null));
        _f.Scopes.UserHasPermissionAsync("ana", StoragePermissions.Access, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(false);

        (await CheckAsync(_file.Id)).Status.ShouldBe(ResultStatus.NotFound);
    }
}
