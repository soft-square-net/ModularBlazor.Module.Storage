using soft.square.net.WebApi.Modules.Storage.UseCases.Access;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Items;

/// <summary>
/// Several items' properties and the caller's rights on each, in one request: for other modules that keep something
/// about files (Module.Media's keywords and descriptions) and must show or change it only where the caller may.
/// Items that do not exist, are in the recycle bin, or on which the caller lacks Read attributes are left out (no
/// error), so the answer is also the access check. At most <see cref="MaxIds"/> ids; duplicates count once.
/// </summary>
public sealed record GetItemsQuery(IReadOnlyList<Guid> Ids) : IQuery<Result<IReadOnlyList<ItemDto>>>
{
    public const int MaxIds = 200;
}

public sealed class GetItemsHandler(ItemAccess access) : IQueryHandler<GetItemsQuery, Result<IReadOnlyList<ItemDto>>>
{
    public async ValueTask<Result<IReadOnlyList<ItemDto>>> Handle(GetItemsQuery query, CancellationToken ct)
    {
        var ids = (query.Ids ?? []).Distinct().ToList();
        if (ids.Count > GetItemsQuery.MaxIds)
            return Result<IReadOnlyList<ItemDto>>.Invalid(new ValidationError($"At most {GetItemsQuery.MaxIds} items at a time."));
        var found = new List<ItemDto>(ids.Count);
        foreach (var id in ids)
        {
            var reached = await access.ReachAsync(id, StorageRights.ReadAttributes, ct);
            if (reached.IsSuccess) found.Add(ItemDto.From(reached.Value.Item, reached.Value.Rights));
        }
        return found;
    }
}
