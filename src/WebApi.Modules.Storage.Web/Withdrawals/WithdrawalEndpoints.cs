using soft.square.net.WebApi.Modules.Storage.UseCases.Withdrawals;

namespace soft.square.net.WebApi.Modules.Storage.Web.Withdrawals;

/// <summary><paramref name="Version"/> null withdraws the whole file (every version); <paramref name="Reason"/>: legal, rights or editorial.</summary>
public sealed record WithdrawRequest(int? Version, string Reason, string? Note);

/// <summary><paramref name="Version"/> null reinstates the whole file.</summary>
public sealed record ReinstateRequest(int? Version);

/// <summary>
/// Takedowns: withdraw a file or one version so no route serves it again (410 Gone, uncached), reinstate it, and read
/// its history. Changing needs <c>storage.withdraw</c> or <c>storage.admin</c> (a legal reinstatement also
/// <c>storage.legal-holds</c>); reading also works with Read attributes on the file.
/// </summary>
public static class WithdrawalEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/items/{id:guid}/withdraw", async (Guid id, WithdrawRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new WithdrawCommand(id, request.Version, request.Reason, request.Note), ct)).ToOkResult())
            .WithName("Storage_Withdraw")
            .WithSummary("Withdraw (take down) a file, or one version, so it is never served again (storage.withdraw): every route answers 410 Gone, renditions and thumbnails are deleted; a legal withdrawal keeps the bytes under a legal hold.");

        app.MapPost("/items/{id:guid}/reinstate", async (Guid id, ReinstateRequest? request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new ReinstateCommand(id, request?.Version), ct)).ToOkResult())
            .WithName("Storage_Reinstate")
            .WithSummary("End the withdrawal of a file, or of one version (storage.withdraw; a legal one also needs storage.legal-holds). Posts are not changed.");

        app.MapGet("/items/{id:guid}/withdrawals", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetWithdrawalsQuery(id), ct)).ToOkResult())
            .WithName("Storage_GetWithdrawals")
            .WithSummary("A file's withdrawals, newest first, the ended ones too; a legal withdrawal's note only for holders of storage.legal-holds.");
    }
}
