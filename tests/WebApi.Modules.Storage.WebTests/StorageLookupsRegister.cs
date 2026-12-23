using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Lookups;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Storage.Core.AccessControl;
using soft.square.net.WebApi.Modules.Storage.Core.GroupAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Lookups;
using soft.square.net.WebApi.Modules.Storage.Web.Lookups;
using soft.square.net.WebApi.SharedKernel;

namespace soft.square.net.WebApi.Modules.Storage.WebTests;

/// <summary>
/// What Storage declares in its lookups (<c>storage.folders</c>, <c>storage.groups</c>), and that the folders' source
/// evaluates the access lists. The host's engine (search, paging, the tree, the permission check) is the platform's.
/// </summary>
public sealed class StorageLookupsRegister
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
    private readonly Recorder _lookups = new();

    public StorageLookupsRegister() => new StorageLookups().Register(_lookups);

    private Definition Named(string name) => _lookups.Definitions.Single(d => d.Name == name);

    [Fact]
    public void DeclaresFoldersAndGroups() => _lookups.Definitions.Select(d => d.Name).ShouldBe(["folders", "groups"]);

    [Fact]
    public void BothNeedTheModulesDoorPermission()
    {
        _lookups.Definitions.ShouldAllBe(d => d.Permission == StoragePermissions.Access);
        StoragePermissions.All.Select(p => p.Name).ShouldContain(StoragePermissions.Access);
    }

    [Fact]
    public void FoldersAreATreeWithArabicTextAndKeyFiltersPickedFromLookups()
    {
        var folders = Named("folders");
        folders.Entity.ShouldBe(typeof(FolderChoice));
        folders.Hierarchy.ShouldBe(nameof(FolderChoice.ParentId));
        folders.HasSource.ShouldBeTrue();
        folders.SearchOn.ShouldBe(["Name", "NameAr", "Path"]);
        folders.Filters.ShouldBe([("TopId", "storage.folders"), ("Groups", "storage.groups"), ("IsPublic", null), ("CanWrite", null)]);
        folders.Columns.ShouldBe(["Path", "IsPublic", "CanWrite"]);

        var row = new FolderChoice { Id = Guid.NewGuid(), Name = "Files", NameAr = "الملفات" };
        folders.Key!.Compile().DynamicInvoke(row).ShouldBe(row.Id);
        folders.Text!.Compile().DynamicInvoke(row).ShouldBe("Files");
        folders.Cultures.Keys.ShouldBe(["ar"]);
        folders.Cultures["ar"].Compile().DynamicInvoke(row).ShouldBe("الملفات");
    }

    [Fact]
    public void GroupsAreKeyedByIdAndNamed()
    {
        var groups = Named("groups");
        groups.Entity.ShouldBe(typeof(StorageGroup));
        groups.SearchOn.ShouldBe(["Name"]);
        var editors = StorageGroup.Create("Editors", null, [], Now);
        groups.Key!.Compile().DynamicInvoke(editors).ShouldBe(editors.Id);
        groups.Text!.Compile().DynamicInvoke(editors).ShouldBe("Editors");
    }

    [Fact]
    public void TheFolderSourceOnlyHoldsFoldersTheCallerMayList()
    {
        var root = Item.CreateTop("acme", FolderRole.Root, "Files",
            [AccessEntry.Create(PrincipalKind.Everyone, null, null, AceType.Allow, StorageRights.Read, AceInheritance.Subfolders | AceInheritance.Files)], Now);
        var open = Item.CreateFolder(root, "Open", "owner-1", Now);
        var closed = Item.CreateFolder(root, "Closed", "owner-1", Now);
        closed.SetAccess(false, [AccessEntry.Create(PrincipalKind.User, "bob", null, AceType.Allow, StorageRights.FullControl, AceInheritance.Subfolders | AceInheritance.Files)], "admin", Now);

        var store = Substitute.For<IStorageStore>();
        store.LiveFoldersAsync(Arg.Any<CancellationToken>()).Returns([root, open, closed]);
        var scopes = Substitute.For<IAccessScopes>();
        scopes.UserId.Returns("ana");
        var groups = Substitute.For<IReadRepository<StorageGroup>>();
        groups.ListAsync(Arg.Any<Ardalis.Specification.ISpecification<StorageGroup>>(), Arg.Any<CancellationToken>()).Returns([]);
        var services = new ServiceCollection()
            .AddSingleton(store).AddSingleton(scopes).AddSingleton(groups).AddSingleton(TimeProvider.System)
            .AddScoped<StorageCaller>().AddScoped<FolderChoices>()
            .BuildServiceProvider();

        using var scope = services.CreateScope();
        var rows = StorageLookups.FolderSource(scope.ServiceProvider).ToList();

        rows.Select(r => r.Name).ShouldBe(["Files", "Open"], ignoreOrder: true);
    }

    public sealed class Definition(string name, Type entity)
    {
        public string Name { get; } = name;
        public Type Entity { get; } = entity;
        public LambdaExpression? Key { get; set; }
        public LambdaExpression? Text { get; set; }
        public Dictionary<string, LambdaExpression> Cultures { get; } = [];
        public string[] SearchOn { get; set; } = [];
        public string? Hierarchy { get; set; }
        public List<(string Property, string? ValueLookup)> Filters { get; } = [];
        public string[] Columns { get; set; } = [];
        public string? Permission { get; set; }
        public bool HasSource { get; set; }
    }

    /// <summary>Records the builder calls (the host's builder is internal to the platform).</summary>
    private sealed class Recorder : ILookupBuilder
    {
        public List<Definition> Definitions { get; } = [];

        public ILookupDefinitionBuilder<T> For<T>(string name) where T : class
        {
            var definition = new Definition(name, typeof(T));
            Definitions.Add(definition);
            return new Builder<T>(definition);
        }
    }

    private sealed class Builder<T>(Definition d) : ILookupDefinitionBuilder<T> where T : class
    {
        public ILookupDefinitionBuilder<T> Key<TKey>(Expression<Func<T, TKey>> key) { d.Key = key; return this; }
        public ILookupDefinitionBuilder<T> Text(Expression<Func<T, string>> text) { d.Text = text; return this; }
        public ILookupDefinitionBuilder<T> Text(string culture, Expression<Func<T, string>> text) { d.Cultures[culture] = text; return this; }
        public ILookupDefinitionBuilder<T> TextField(string property) => this;
        public ILookupDefinitionBuilder<T> Render(Func<LookupItem, string> render) => this;
        public ILookupDefinitionBuilder<T> SearchOn(params string[] properties) { d.SearchOn = properties; return this; }
        public ILookupDefinitionBuilder<T> Where(Expression<Func<T, bool>> predicate) => this;
        public ILookupDefinitionBuilder<T> OrderBy<TValue>(Expression<Func<T, TValue>> order, bool descending = false) => this;
        public ILookupDefinitionBuilder<T> ParentField(string property) => this;
        public ILookupDefinitionBuilder<T> Hierarchy(string parentProperty, string? leafProperty = null) { d.Hierarchy = parentProperty; return this; }
        public ILookupDefinitionBuilder<T> FilterOn(string property, string? label = null, string? valueLookup = null) { d.Filters.Add((property, valueLookup)); return this; }
        public ILookupDefinitionBuilder<T> FieldLabel(string property, string culture, string label) => this;
        public ILookupDefinitionBuilder<T> ColumnDisplay(string property, string display) => this;
        public ILookupDefinitionBuilder<T> FoldArabic() => this;
        public ILookupDefinitionBuilder<T> Columns(params string[] properties) { d.Columns = properties; return this; }
        public ILookupDefinitionBuilder<T> Permission(string permission) { d.Permission = permission; return this; }
        public ILookupDefinitionBuilder<T> Label(string label, string? description = null) => this;
        public ILookupDefinitionBuilder<T> Source(Func<IServiceProvider, IQueryable<T>> source) { d.HasSource = true; return this; }
    }
}
