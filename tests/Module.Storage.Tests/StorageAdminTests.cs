using System.Text.Json;
using System.Text.RegularExpressions;
using soft.square.net.Module.Storage.Pages;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>The admin pages: sizes as people read them, and every text of the pages translated into Arabic.</summary>
public sealed partial class StorageAdminTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(10L * 1024 * 1024 * 1024, "10 GB")]
    public void Sizes(long bytes, string text) => StorageAdmin.Size(bytes).ShouldBe($"\u2068{text}\u2069"); // one run: see SizeDirectionTests

    [Fact]
    public void EveryTextOfTheAdminPagesHasAnArabicTranslation()
    {
        var module = Path.Combine(RepoRoot(), "src", "Module.Storage");
        using var arabic = JsonDocument.Parse(File.ReadAllText(Path.Combine(module, "i18n", "ar.json")));
        var keys = arabic.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var missing = new[] { "Pages/StorageAdmin.razor", "Pages/StorageAdmin.razor.cs", "Pages/StorageLocation.razor", "Pages/StorageQuotas.razor", "Pages/StorageQuotas.razor.cs", "Pages/Files.Quota.cs", "Pages/StorageConnections.razor", "Pages/StorageConnections.razor.cs" }
            .SelectMany(f => Texts().Matches(File.ReadAllText(Path.Combine(module, f))))
            .Select(m => m.Groups[1].Value.Replace("\\\"", "\""))
            .Where(k => !keys.Contains(k))
            .Distinct()
            .ToList();
        missing.ShouldBeEmpty();
    }

    [GeneratedRegex(@"L\[""((?:[^""\\]|\\.)*)""")]
    private static partial Regex Texts();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ModularBlazor.Module.Storage.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
