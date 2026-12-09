namespace soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;

/// <summary>What a node stands for in the quota tree.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<QuotaKind>))]
public enum QuotaKind
{
    /// <summary>The whole tenant: the root. Its limit is the tenant's placement quota, so it rarely has a row.</summary>
    Tenant,
    /// <summary>An Organization unit (a department, a section...).</summary>
    Unit,
    /// <summary>One person, charged for every version they uploaded.</summary>
    User,
    /// <summary>
    /// A collection (the central archive keeps one per publication): a cap under the tenant for the files of one collection folder.
    /// Its scope is the unit scope of the folder's own id (the folder is bound to it), so the charge chain needs no change; it is
    /// set by <c>storage.lifecycle</c> services, not from the org tree, and the org sync leaves it alone.
    /// </summary>
    Collection
}

/// <summary>How a node's limit is shared with the nodes below it (decision D14).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<QuotaMode>))]
public enum QuotaMode
{
    /// <summary>
    /// The limits of the children add up to at most this node's limit: each child is guaranteed its share, and what is left
    /// (the pool) serves files charged to the node itself and children that may borrow.
    /// </summary>
    Allocated,
    /// <summary>The children's limits may add up to more (overbooking): each is a ceiling, and this limit still holds for the total.</summary>
    Cap
}

/// <summary>
/// A scope's limits: the tenant, a unit or a user. The scope is its address (<see cref="QuotaScopes"/>). A node without a
/// limit has no ceiling of its own; the nodes above it still apply. Usage is not here but in <see cref="UsageCounter"/>.
/// </summary>
public sealed class QuotaNode : AggregateRoot<Guid>, ITenantOwned
{
    public const int ScopeLength = 160;
    public const int NameLength = 200;
    public const int PathLength = 1000;
    public const int WarnLength = 40;
    public const int UserIdLength = 128;

    /// <summary>Warn at 80 and 95 percent.</summary>
    public const string DefaultWarnAt = "80,95";

    private QuotaNode() { } // EF Core

    public string TenantId { get; set; } = "";
    public string Scope { get; private set; } = "";
    public QuotaKind Kind { get; private set; }
    /// <summary>The unit (or user) as the quota page names it; refreshed from Organization.</summary>
    public string Name { get; private set; } = "";
    /// <summary>The unit's path in the org tree, as the replica gave it (<c>/{root}/{sector}/{department}</c>); null for the tenant and users.</summary>
    public string? UnitPath { get; private set; }
    /// <summary>The node whose limit this one is divided from: the unit above, or "tenant"; null for the tenant and for users.</summary>
    public string? ParentScope { get; private set; }

    /// <summary>Bytes; null: no limit of its own.</summary>
    public long? Limit { get; private set; }
    public QuotaMode Mode { get; private set; } = QuotaMode.Allocated;
    /// <summary>A child of an <see cref="QuotaMode.Allocated"/> parent may go past its share, into the parent's pool.</summary>
    public bool MayBorrow { get; private set; }
    /// <summary>Tenant and units: the limit of each user below that has none of their own (the nearest one up the tree).</summary>
    public long? DefaultUserLimit { get; private set; }
    /// <summary>Percent of the limit at which a warning event goes out, ascending, comma separated.</summary>
    public string WarnAt { get; private set; } = DefaultWarnAt;
    /// <summary>After an org move: the unit's allocation no longer fits its new parent. Nothing is blocked; the parent's manager fixes it.</summary>
    public bool OverAllocated { get; private set; }
    /// <summary>The tenant node: limits are enforced (refuse writes) rather than only reported; null: the host's setting.</summary>
    public bool? Enforce { get; private set; }

    public DateTimeOffset SetAt { get; private set; }
    public string SetBy { get; private set; } = "";
    public int Version { get; private set; }

    public IReadOnlyList<int> WarnLevels => ParseWarnAt(WarnAt);

    public static QuotaNode Create(QuotaKind kind, string scope, string name, string? unitPath, string? parentScope, string by, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > ScopeLength) throw new DomainException("A quota node needs a scope.");
        return new QuotaNode
        {
            Id = Guid.CreateVersion7(now),
            Kind = kind,
            Scope = scope,
            Name = Clip(name, NameLength),
            UnitPath = unitPath is { Length: > 0 } ? Clip(unitPath, PathLength) : null,
            ParentScope = kind == QuotaKind.Unit ? parentScope ?? QuotaScopes.Tenant : null,
            SetAt = now,
            SetBy = Clip(by, UserIdLength)
        };
    }

    /// <summary>Sets the limits (<paramref name="limit"/> null: none). The allocation rules are checked by the caller (<see cref="QuotaRules"/>).</summary>
    public void SetLimits(long? limit, QuotaMode mode, bool mayBorrow, long? defaultUserLimit, string? warnAt, string by, DateTimeOffset now)
    {
        if (limit is < 0 || defaultUserLimit is < 0) throw new DomainException("A quota cannot be negative.");
        if (Kind == QuotaKind.User && (defaultUserLimit is not null || mode != QuotaMode.Allocated))
            throw new DomainException("A user's quota is one limit.");
        Limit = limit;
        Mode = mode;
        MayBorrow = mayBorrow;
        DefaultUserLimit = defaultUserLimit;
        WarnAt = NormalizeWarnAt(warnAt);
        Touch(by, now);
    }

    public void SetEnforce(bool? enforce, string by, DateTimeOffset now)
    {
        if (Kind != QuotaKind.Tenant) throw new DomainException("Only the tenant's node switches enforcing.");
        Enforce = enforce;
        Touch(by, now);
    }

    /// <summary>The unit moved in Organization (or was renamed): new place in the tree.</summary>
    public void Relocate(string name, string? unitPath, string? parentScope, DateTimeOffset now)
    {
        Name = Clip(name, NameLength);
        UnitPath = unitPath is { Length: > 0 } ? Clip(unitPath, PathLength) : null;
        ParentScope = Kind == QuotaKind.Unit ? parentScope ?? QuotaScopes.Tenant : null;
        SetAt = now;
        Version++;
    }

    public void FlagOverAllocated(bool over)
    {
        OverAllocated = over;
        Version++;
    }

    /// <summary>A node with nothing set carries no information: it can go.</summary>
    public bool IsEmpty => Limit is null && DefaultUserLimit is null && !MayBorrow && Enforce is null;

    public static string NormalizeWarnAt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DefaultWarnAt;
        var levels = ParseWarnAt(value);
        if (levels.Count == 0) throw new DomainException("Warning levels are percentages from 1 to 100, like 80,95.");
        return string.Join(',', levels);
    }

    public static IReadOnlyList<int> ParseWarnAt(string? value) =>
        [.. (value ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Where(n => n is >= 1 and <= 100).Distinct().Order().Take(4)];

    private void Touch(string by, DateTimeOffset now)
    {
        SetAt = now;
        SetBy = Clip(by, UserIdLength);
        Version++;
    }

    private static string Clip(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length > max ? text[..max] : text;
    }
}

/// <summary>Quota scopes, the nodes' addresses: <c>tenant</c>, <c>unit:{id}</c> (the id as 32 hex digits, like org paths) and <c>user:{sub}</c>.</summary>
public static class QuotaScopes
{
    public const string Tenant = "tenant";

    public static string Unit(Guid unitId) => "unit:" + unitId.ToString("N");

    public static string User(string userId) => "user:" + userId;

    public static bool IsUnit(string scope) => scope.StartsWith("unit:", StringComparison.Ordinal);

    public static bool IsUser(string scope) => scope.StartsWith("user:", StringComparison.Ordinal);

    public static Guid? UnitIdOf(string scope) =>
        IsUnit(scope) && Guid.TryParseExact(scope.AsSpan(5), "N", out var id) ? id : null;
}
