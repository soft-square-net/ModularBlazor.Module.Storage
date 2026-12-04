using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Items;

/// <summary>
/// Several items' properties and the caller's rights on each, in one request: for other modules that keep something
/// about files (Module.Media's keywords and descriptions) and must show or change it only where the caller may.
/// Items that do not exist, are in the recycle bin, or on which the caller lacks Read attributes are left out (no
/// error), so the answer is also the access check. Files in a public folder carry their <see cref="ItemDto.PublicPath"/>,
/// and clean files with a thumbnail a short-lived <see cref="ItemDto.ThumbnailUrl"/>, as in a folder listing. At most <see cref="MaxIds"/> ids; duplicates count once.
/// </summary>
public sealed record GetItemsQuery(IReadOnlyList<Guid> Ids) : IQuery<Result<IReadOnlyList<ItemDto>>>
{
    public const int MaxIds = 200;
}

public sealed class GetItemsHandler(ItemAccess access, ThumbnailLinks thumbnails, ITenantContext tenant) : IQueryHandler<GetItemsQuery, Result<IReadOnlyList<ItemDto>>>
{
    public async ValueTask<Result<IReadOnlyList<ItemDto>>> Handle(GetItemsQuery query, CancellationToken ct)
    {
        var ids = (query.Ids ?? []).Distinct().ToList();
        if (ids.Count > GetItemsQuery.MaxIds)
            return Result<IReadOnlyList<ItemDto>>.Invalid(new ValidationError($"At most {GetItemsQuery.MaxIds} items at a time."));
        var items = new List<Item>(ids.Count);
        var found = new List<ItemDto>(ids.Count);
        foreach (var id in ids)
        {
            var reached = await access.ReachAsync(id, StorageRights.ReadAttributes, ct);
            if (!reached.IsSuccess) continue;
            var item = reached.Value.Item;
            var dto = ItemDto.From(item, reached.Value.Rights);
            if (!item.IsFolder && ImageSources.IsPublic(reached.Value.Chain))
                dto = dto with { PublicPath = $"{ImageSources.PublicPath(tenant.Required.Id, item.Id)}/{Uri.EscapeDataString(item.Name)}" };
            items.Add(item);
            found.Add(dto);
        }
        // Thumbnails only for what the caller may open (List folder / Read data), as the explorer shows them.
        var readable = found.Where(f => ((StorageRights)f.Rights).HasFlag(StorageRights.ListFolder)).Select(f => f.Id).ToHashSet();
        var withThumbnails = await thumbnails.AddAsync([.. items.Where(i => readable.Contains(i.Id))], found, ct);
        return withThumbnails.ToList();
    }
}
