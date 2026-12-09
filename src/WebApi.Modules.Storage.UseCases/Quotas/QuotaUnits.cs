using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

/// <summary>What a set of files costs one unit and one person: bytes of every version, and how many versions.</summary>
public sealed record Charges(IReadOnlyDictionary<(Guid? Unit, string User), (long Bytes, int Versions)> Parts)
{
    public long Bytes => Parts.Values.Sum(p => p.Bytes);
    public int Versions => Parts.Values.Sum(p => p.Versions);
}

/// <summary>
/// Which unit a folder or file is charged to (decision D15): the nearest folder going up with a unit of its own; a home
/// folder is charged to its owner's primary unit; anything else to the tenant (null).
/// </summary>
public sealed class QuotaUnits(IUnitTree tree)
{
    /// <summary>The unit of the last item of <paramref name="chain"/> (the top folder first).</summary>
    public async Task<Guid?> UnitOfAsync(IReadOnlyList<Item> chain, CancellationToken ct)
    {
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            if (chain[i].UnitId is { } unit) return unit;
            if (chain[i].Role == FolderRole.Home) return await tree.PrimaryUnitOfAsync(chain[i].OwnerId, ct);
        }
        return null;
    }

    /// <summary>
    /// What the files of <paramref name="items"/> (the item first, then everything below it) cost, by unit and by the person
    /// who made each version. <paramref name="rootUnit"/> is the unit of the first item.
    /// </summary>
    public async Task<Charges> ChargesOfAsync(Guid? rootUnit, IReadOnlyList<Item> items, CancellationToken ct)
    {
        var unitOf = new Dictionary<Guid, Guid?>();
        var parts = new Dictionary<(Guid?, string), (long, int)>();
        var primary = new Dictionary<string, Guid?>();
        foreach (var item in items.OrderBy(i => i.Depth))
        {
            Guid? unit;
            if (unitOf.Count == 0) unit = rootUnit;
            else if (item.UnitId is { } own) unit = own;
            else if (item.Role == FolderRole.Home)
            {
                if (!primary.TryGetValue(item.OwnerId, out unit)) primary[item.OwnerId] = unit = await tree.PrimaryUnitOfAsync(item.OwnerId, ct);
            }
            else unit = item.ParentId is { } p && unitOf.TryGetValue(p, out var inherited) ? inherited : rootUnit;
            unitOf[item.Id] = unit;
            if (item.IsFolder) continue;
            foreach (var version in item.Versions)
            {
                var key = (unit, version.CreatedBy);
                parts[key] = parts.TryGetValue(key, out var have) ? (have.Item1 + version.Size, have.Item2 + 1) : (version.Size, 1);
            }
        }
        return new Charges(parts.ToDictionary(p => p.Key, p => (p.Value.Item1, p.Value.Item2)));
    }

    /// <summary>
    /// The files that go where the first item goes: the first item's own files, and those of the folders below that have no
    /// unit of their own (a folder with its own unit, and what is below it, keeps it).
    /// </summary>
    public static (long Bytes, int Versions) InheritingBytes(IReadOnlyList<Item> items)
    {
        var inherits = new HashSet<Guid>();
        long bytes = 0;
        var versions = 0;
        foreach (var item in items.OrderBy(i => i.Depth))
        {
            var takes = inherits.Count == 0 || (item.ParentId is { } p && inherits.Contains(p) && item.UnitId is null && item.Role != FolderRole.Home);
            if (!takes) continue;
            inherits.Add(item.Id);
            if (item.IsFolder) continue;
            bytes += item.Versions.Sum(v => v.Size);
            versions += item.Versions.Count;
        }
        return (bytes, versions);
    }
}
