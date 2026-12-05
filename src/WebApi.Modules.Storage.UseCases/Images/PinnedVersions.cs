using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Images;

/// <summary>
/// Which versions of a public file anyone may read by number (MD2): the current one, and a version another module pins
/// with a hold on that very version (Content holds the version a published post shows: owner <c>content</c>, reference
/// <c>post:{id}</c>). A whole-file hold or a legal hold makes nothing public: a legal hold keeps evidence, it does not
/// publish it, and an old version that nobody pins stays private (a file is often replaced because the old bytes were
/// wrong). Releasing the hold (a republish, an unpublish) stops serving the version: its URLs redirect to the current one.
/// </summary>
public static class PinnedVersions
{
    /// <summary>The path segment of a pinned version in public URLs: <c>v3</c>.</summary>
    public static string Segment(int number) => $"v{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>Reads <c>v3</c> (1 to 999999).</summary>
    public static bool TryParse(string? segment, out int number)
    {
        number = 0;
        return segment is { Length: >= 2 and <= 7 } && segment[0] == 'v'
               && int.TryParse(segment.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number)
               && number >= 1;
    }

    /// <summary>Whether a hold makes its version public (see the type).</summary>
    public static bool Publishes(Hold hold, int number) => hold.FileVersion == number && !hold.Legal;

    /// <summary>The versions of the file that anyone may read by number: the current one, and the pinned ones it still has.</summary>
    public static IReadOnlySet<int> Servable(Item item, IEnumerable<Hold> holds)
    {
        var numbers = new HashSet<int>();
        if (item.CurrentVersion > 0) numbers.Add(item.CurrentVersion);
        foreach (var hold in holds)
            if (hold.ItemId == item.Id && hold.FileVersion is { } n && !hold.Legal && item.Versions.Any(v => v.Number == n))
                numbers.Add(n);
        return numbers;
    }

    /// <summary>Whether version <paramref name="number"/> of the file may be read anonymously by number.</summary>
    public static async Task<bool> ServableAsync(IStorageStore store, Item item, int number, CancellationToken ct) =>
        number == item.CurrentVersion
        || (item.Versions.Any(v => v.Number == number) && (await store.HoldsOfAsync([item.Id], ct)).Any(h => Publishes(h, number)));
}
