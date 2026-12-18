using System.Globalization;
using soft.square.net.Module.Storage.Pages;
using soft.square.net.Share.All.Localization;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>The quota strip's names: the interface's words follow the reader's language, data stays as it is stored.</summary>
public sealed class QuotaStripTests
{
    [Theory]
    [InlineData("ar", QuotaKind.Tenant, "The tenant", "المستأجر")]
    [InlineData("en", QuotaKind.Tenant, "The tenant", "The tenant")]
    [InlineData("ar", QuotaKind.User, "", "أنت")]
    [InlineData("en", QuotaKind.User, "", "You")]
    [InlineData("ar", QuotaKind.User, "Ana", "Ana")]
    [InlineData("ar", QuotaKind.Unit, "Sports desk", "Sports desk")]
    public void Names(string culture, QuotaKind kind, string sent, string shown)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            // The host's localizer, reading this module's embedded i18n/{culture}.json.
            var texts = new EmbeddedJsonStringLocalizerFactory().Create(typeof(Files));
            Files.BarName(new QuotaBar { Kind = kind, Name = sent }, texts).ShouldBe(shown);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
