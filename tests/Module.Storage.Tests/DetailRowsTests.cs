using soft.square.net.Module.Storage.Pages;
using soft.square.net.ModularBlazor.Abstractions.Lookups;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>The details pane's rows from a <c>file-details</c> lookup item (Module.Media's descriptions and keywords).</summary>
public sealed class DetailRowsTests
{
    private const string Rows = """[{"label":"Description","value":"Cairo tower"},{"label":"Keywords","value":""}]""";

    [Theory]
    [InlineData("rows")]
    [InlineData("Rows")] // a provider's lookup column keeps its C# name
    [InlineData("ROWS")]
    public void Reads_the_rows_extra_whatever_its_case(string key)
    {
        var item = new LookupItem("1", "x") { Extra = new Dictionary<string, string?> { [key] = Rows } };

        var rows = Files.ParseRows(item).ToList();

        rows.ShouldHaveSingleItem().Value.ShouldBe("Cairo tower");
    }

    [Fact]
    public void No_rows_or_bad_json_is_no_rows()
    {
        Files.ParseRows(new LookupItem("1", "x")).ShouldBeEmpty();
        Files.ParseRows(new LookupItem("1", "x") { Extra = new Dictionary<string, string?> { ["rows"] = "not json" } }).ShouldBeEmpty();
    }
}
