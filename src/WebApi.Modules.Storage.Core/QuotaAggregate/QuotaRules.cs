namespace soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;

/// <summary>A node's limits and use, as the rules see them.</summary>
public sealed record QuotaFigures(string Scope, string Name, long? Limit, QuotaMode Mode, bool MayBorrow, long Used, long Pending)
{
    /// <summary>Kept bytes and bytes of uploads under way.</summary>
    public long Load => Used + Pending;

    public long? Remaining => Limit is { } limit ? Math.Max(0, limit - Load) : null;
}

/// <summary>A node on a write's chain with its children (the nodes divided from it); the children matter to an Allocated node only.</summary>
public sealed record QuotaLink(QuotaFigures Self, IReadOnlyList<QuotaFigures> Children);

/// <summary>Why a write is refused: the node that has no room, and what it has left.</summary>
public sealed record QuotaRefusal(string Scope, string Name, long Remaining, long? Limit);

/// <summary>Why a limit cannot be set: the allocation would give out more than the parent has.</summary>
public sealed record AllocationProblem(string Scope, long Limit, long Allocated, string Message);

/// <summary>
/// The quota tree's rules, without a database (decisions D14 to D16): whether a write of <c>n</c> bytes fits along its
/// chain, and whether a division of a limit among the children adds up.
/// </summary>
public static class QuotaRules
{
    /// <summary>
    /// A write of <paramref name="bytes"/> charged along <paramref name="chain"/>, the node it is charged to first and the
    /// root last. At every node with a limit: use + uploads under way + the write must fit. For a node divided as
    /// <see cref="QuotaMode.Allocated"/> the share of every child is guaranteed: a write past a child's share (it may
    /// borrow, or has no limit) is taken from the pool, which is the limit less every child's share, and the pool also
    /// serves the files charged to the node itself. A child that may borrow is checked against the pool instead of its own limit.
    /// </summary>
    public static QuotaRefusal? Check(IReadOnlyList<QuotaLink> chain, long bytes)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            var link = chain[i];
            var self = link.Self;
            var below = i > 0 ? chain[i - 1].Self : null;
            var parent = i + 1 < chain.Count ? chain[i + 1].Self : null;

            if (self.Limit is not { } limit) continue;

            // A child that may borrow is held by its parent's pool (checked at the parent), not by its own limit.
            var borrows = self.MayBorrow && parent is { Mode: QuotaMode.Allocated, Limit: not null };
            if (!borrows && self.Load + bytes > limit) return new QuotaRefusal(self.Scope, self.Name, self.Remaining ?? 0, limit);

            // A borrower past its own limit is held by the parent's pool alone; its own pool is not asked.
            var pastOwn = borrows && self.Load + bytes > limit;
            if (self.Mode == QuotaMode.Allocated && !pastOwn)
            {
                // A write inside the child's own share is guaranteed: the pool is not asked.
                var inShare = below?.Limit is { } share && below.Load + bytes <= share;
                if (!inShare && PoolUse(link, below, bytes) > Pool(link))
                    return new QuotaRefusal(self.Scope, self.Name, Math.Max(0, Pool(link) - PoolUse(link, below, 0)), limit);
            }
        }
        return null;
    }

    /// <summary>What a node with <paramref name="children"/> keeps for itself: its limit less the children's shares (0 without a limit).</summary>
    public static long Pool(QuotaLink link) =>
        link.Self.Limit is { } limit ? Math.Max(0, limit - link.Children.Sum(c => c.Limit ?? 0)) : 0;

    /// <summary>
    /// What is taken from the node's pool: the node's own files (its use less its children's use) and every child's use
    /// past its share, plus <paramref name="bytes"/> charged through <paramref name="through"/> (null: to the node itself).
    /// </summary>
    public static long PoolUse(QuotaLink link, QuotaFigures? through, long bytes)
    {
        var childLoad = link.Children.Sum(c => c.Load);
        var direct = Math.Max(0, link.Self.Load - childLoad);
        var overflow = 0L;
        foreach (var child in link.Children)
        {
            var load = child.Load + (through is not null && child.Scope == through.Scope ? bytes : 0);
            overflow += Math.Max(0, load - (child.Limit ?? 0));
        }
        return direct + (through is null ? bytes : 0) + overflow;
    }

    /// <summary>
    /// Whether <paramref name="limit"/> can be given to a node divided from <paramref name="parent"/> (an Allocated node with a
    /// limit): the limits of all its children, this one included, add up to at most the parent's limit.
    /// </summary>
    public static AllocationProblem? CheckAllocation(QuotaFigures parent, string childScope, long? limit, IReadOnlyList<QuotaFigures> siblings)
    {
        if (parent.Mode != QuotaMode.Allocated || parent.Limit is not { } total || limit is not { } mine) return null;
        var others = siblings.Where(s => s.Scope != childScope).Sum(s => s.Limit ?? 0);
        return others + mine > total
            ? new AllocationProblem(parent.Scope, mine, others, $"'{parent.Name}' has {total:N0} bytes, {others:N0} are given to the others: at most {Math.Max(0, total - others):N0} left.")
            : null;
    }

    /// <summary>Whether a node can be given <paramref name="limit"/> and <paramref name="mode"/> given what it already allocated to its children.</summary>
    public static AllocationProblem? CheckDivision(QuotaFigures node, long? limit, QuotaMode mode, IReadOnlyList<QuotaFigures> children)
    {
        if (mode != QuotaMode.Allocated || limit is not { } total) return null;
        var given = children.Sum(c => c.Limit ?? 0);
        return given > total
            ? new AllocationProblem(node.Scope, total, given, $"'{node.Name}' has given {given:N0} bytes to the units below it: the limit cannot be less.")
            : null;
    }

    /// <summary>
    /// A user's limit: their own, else the nearest <see cref="QuotaNode.DefaultUserLimit"/> up the chain (the unit the file is
    /// charged to first), else none.
    /// </summary>
    public static long? UserLimit(long? own, IEnumerable<long?> defaultsFromLeafToRoot) => own ?? defaultsFromLeafToRoot.FirstOrDefault(d => d is not null);

    /// <summary>The warning level (from <paramref name="levels"/>, percent) a load has reached; 100 or more when over the limit; 0 below the first.</summary>
    public static int Level(long load, long? limit, IReadOnlyList<int> levels)
    {
        if (limit is not { } l || l <= 0) return 0;
        if (load > l) return 101;
        var percent = (int)(load * 100 / l);
        return levels.Where(level => percent >= level).DefaultIfEmpty(0).Max();
    }
}
