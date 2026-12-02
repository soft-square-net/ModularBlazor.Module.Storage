using System.Security.Cryptography;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Office;

/// <summary>The office editor's rules that need no engine: discovery, the proof check, the editor's address.</summary>
public sealed class OfficeRules
{
    private const string Discovery = """
        <?xml version="1.0" encoding="utf-8"?>
        <wopi-discovery>
          <net-zone name="external-http">
            <app favIconUrl="http://office:9980/browser/1/images/x-office-document.svg" name="writer">
              <action default="true" ext="docx" name="edit" urlsrc="http://office:9980/browser/1/cool.html?"/>
              <action ext="odt" name="edit" urlsrc="http://office:9980/browser/1/cool.html?"/>
              <action ext="pdf" name="view" urlsrc="http://office:9980/browser/1/cool.html?"/>
            </app>
            <app name="application/vnd.oasis.opendocument.text">
              <action default="true" ext="" name="edit" urlsrc="http://office:9980/browser/1/cool.html?"/>
            </app>
            <app name="Capabilities">
              <action ext="" name="getinfo" urlsrc="http://office:9980/hosting/capabilities"/>
            </app>
          </net-zone>
          <proof-key exponent="AQAB" modulus="AAEC" oldexponent="AQAB" oldmodulus="AwQF" value="x" oldvalue="y"/>
        </wopi-discovery>
        """;

    [Fact]
    public void DiscoveryListsTheExtensionsAndWhichOfThemCanBeEdited()
    {
        var discovery = WopiDiscovery.Parse(Discovery);

        discovery.Extensions.Keys.Order().ShouldBe(["docx", "odt", "pdf"]);
        discovery.Extensions["docx"].ShouldBeTrue();
        discovery.Extensions["pdf"].ShouldBeFalse();
        discovery.Current.ShouldBe(new WopiProofKey("AAEC", "AQAB"));
        discovery.Old.ShouldBe(new WopiProofKey("AwQF", "AQAB"));
    }

    [Fact]
    public void AnActionFallsBackToEditThenView()
    {
        var discovery = WopiDiscovery.Parse(Discovery);

        discovery.Action("DOCX", "view")!.Name.ShouldBe("edit"); // no "view" for docx: the edit page opens read-only
        discovery.Action(".pdf", "view")!.Name.ShouldBe("view");
        discovery.Action("xlsx", "view").ShouldBeNull();
    }

    [Fact]
    public void AProofHoldsWithTheCurrentKeyOrAfterARotation()
    {
        using var current = RSA.Create(2048);
        using var old = RSA.Create(2048);
        var proof = Signed("token-1", "http://gateway/api/storage/wopi/acme/files/x?access_token=token-1", 638_700_000_000_000_000, current, old);

        WopiProofVerifier.Verify(proof, Key(current), Key(old)).ShouldBeTrue();
        // A signature by a key we do not know as current is not enough...
        WopiProofVerifier.Verify(proof with { Proof = null }, Key(current), null).ShouldBeFalse();
        // ...but a request signed by the old key alone holds while discovery lists it as old.
        WopiProofVerifier.Verify(proof with { Proof = proof.ProofOld, ProofOld = null }, Key(current), Key(old)).ShouldBeTrue();
        // We read the keys before the rotation (we know only the old one as "current"): X-WOPI-ProofOld holds with it.
        WopiProofVerifier.Verify(proof, Key(old), null).ShouldBeTrue();
    }

    [Fact]
    public void AProofOfAnotherUrlTokenOrTimeFails()
    {
        using var key = RSA.Create(2048);
        var proof = Signed("token-1", "http://gateway/api/storage/wopi/acme/files/x?access_token=token-1", 638_700_000_000_000_000, key, key);

        WopiProofVerifier.Verify(proof with { Url = proof.Url.Replace("acme", "other") }, Key(key), null).ShouldBeFalse();
        WopiProofVerifier.Verify(proof with { AccessToken = "token-2" }, Key(key), null).ShouldBeFalse();
        WopiProofVerifier.Verify(proof with { Timestamp = proof.Timestamp + 1 }, Key(key), null).ShouldBeFalse();
        WopiProofVerifier.Verify(proof with { Proof = "not base64!" , ProofOld = null }, Key(key), null).ShouldBeFalse();
        WopiProofVerifier.Verify(proof, null, null).ShouldBeFalse();
    }

    [Fact]
    public void TheUrlIsSignedInUpperCase()
    {
        using var key = RSA.Create(2048);
        var proof = Signed("t", "http://gateway/api/storage/wopi/acme/files/x?access_token=t", 1, key, key);

        WopiProofVerifier.Verify(proof with { Url = proof.Url.ToUpperInvariant() }, Key(key), null).ShouldBeTrue();
    }

    [Fact]
    public void TheEditorUrlCarriesWopiSrcAndTheLanguageWithoutPlaceholders()
    {
        var wopi = new Uri("http://gateway/api/storage/wopi/acme/files/0b0e5c3e-6a39-4d55-9a0b-3a5c0f6f8f21");

        var url = OfficeFiles.EditorUrl("https://office.example.com/browser/1/cool.html?<ui=UI_LLCC&><rs=DC_LLCC&>", wopi, "ar");

        url.AbsoluteUri.ShouldBe("https://office.example.com/browser/1/cool.html?WOPISrc="
            + Uri.EscapeDataString(wopi.AbsoluteUri) + "&lang=ar");
        OfficeFiles.EditorUrl("https://office.example.com/cool.html?a=1", wopi, "x;y").Query.ShouldNotContain("lang=");
        OfficeFiles.EditorUrl("https://office.example.com/cool.html", wopi, "en-US").Query.ShouldContain("?WOPISrc=");
    }

    [Theory]
    [InlineData("report.DOCX", "docx")]
    [InlineData("archive.tar.gz", "gz")]
    [InlineData("README", null)]
    [InlineData("dot.", null)]
    public void TheExtensionIsTheLastOneInLowerCase(string name, string? extension) =>
        OfficeFiles.Extension(name).ShouldBe(extension);

    [Theory]
    [InlineData("https://app.example.com/files?folder=1", "https://app.example.com")]
    [InlineData("http://localhost:5070/", "http://localhost:5070")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("https://user@app.example.com", null)]
    [InlineData(null, null)]
    public void TheHostOriginIsAnHttpOriginOrNothing(string? value, string? origin) =>
        OfficeFiles.Origin(value).ShouldBe(origin);

    private static WopiProofKey Key(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return new WopiProofKey(Convert.ToBase64String(p.Modulus!), Convert.ToBase64String(p.Exponent!));
    }

    /// <summary>A request as the engine signs it: X-WOPI-Proof with <paramref name="current"/>, X-WOPI-ProofOld with <paramref name="old"/>.</summary>
    private static WopiProof Signed(string token, string url, long timestamp, RSA current, RSA old)
    {
        var data = WopiProofVerifier.SignedBytes(token, url, timestamp);
        return new WopiProof(token, url, timestamp,
            Convert.ToBase64String(current.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)),
            Convert.ToBase64String(old.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
    }
}
