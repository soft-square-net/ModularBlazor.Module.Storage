using System.Globalization;
using Microsoft.Extensions.Localization;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.Pages;
using soft.square.net.Share.All.Localization;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>
/// Sizes on a right-to-left page: each one is a run with a direction of its own (U+2068 … U+2069), or the page shows
/// "0 B" as "B 0" and "0 B / 5 GB" as "B / 5 GB 0". The translated sentence around a size stays right to left.
/// </summary>
public sealed class SizeDirectionTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(5 * Gb, "5 GB")]
    public void A_quota_size_is_one_run(long bytes, string text) => QuotaFormat.Size(bytes).ShouldBe($"\u2068{text}\u2069");

    [Fact]
    public void The_quota_strip_keeps_used_before_limit()
    {
        var bar = new QuotaBar { Kind = QuotaKind.Tenant, Name = "The tenant", Used = 0, Pending = 0, Limit = 5 * Gb };

        Files.BarText(bar).ShouldBe("\u2068\u20680 B\u2069 / \u20685 GB\u2069\u2069");
    }

    [Fact]
    public void A_translated_sentence_holds_the_sizes_without_becoming_left_to_right()
    {
        var text = InArabic(l => l["{0} of {1}", StorageAdmin.Size(0), StorageAdmin.Size(5 * Gb)].Value);

        text.ShouldBe("\u20680 B\u2069 من \u20685 GB\u2069");
    }

    [Fact]
    public void Bytes_named_in_arabic_take_the_direction_of_the_word() =>
        InArabic(l => Files.SizeText(12, l)).ShouldBe("\u206812 بايت\u2069");

    [Fact]
    public void The_power_in_the_price_note_is_one_run() =>
        InArabic(l => l["Prices are per GB (2^30 bytes) and month; restores per GB restored, by speed, and per 1000 requests. Enter the figures of your own contract."].Value)
            .ShouldContain("\u20662^30\u2069");

    /// <summary>The host's localizer in Arabic, reading this module's embedded i18n/ar.json.</summary>
    private static string InArabic(Func<IStringLocalizer, string> read)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ar");
        try
        {
            return read(new EmbeddedJsonStringLocalizerFactory().Create(typeof(Files)));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
