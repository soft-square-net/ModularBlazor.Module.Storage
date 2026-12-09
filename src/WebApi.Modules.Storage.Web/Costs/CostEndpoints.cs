using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Costs;

namespace soft.square.net.WebApi.Modules.Storage.Web.Costs;

public sealed record SetPricesRequest(string Currency, IReadOnlyList<PriceInput> Prices);

/// <summary>
/// Costs: the tenant's editable price table (placeholders until it enters its own), what each provider offers per tier, and the
/// monthly cost report per tenant, unit or collection. <c>storage.admin</c> (the report also <c>storage.lifecycle</c>); the use cases check.
/// </summary>
public static class CostEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/admin/costs", async (string month, string? by, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetCostReportQuery(month, by ?? "tenant"), ct)).ToOkResult())
            .WithName("Storage_GetCostReport")
            .WithSummary("The month's estimated storage cost (month is yyyy-MM; by is tenant, unit or collection): GB-months per tier and provider from the daily usage snapshots times the price table, plus the month's restores. Estimates, and placeholders unless the tenant entered its prices.");

        app.MapPost("/admin/costs/snapshot", async (ISender sender, CancellationToken ct) => (await sender.Send(new TakeSnapshotCommand(), ct)).ToOkResult())
            .WithName("Storage_TakeUsageSnapshot")
            .WithSummary("Takes today's usage snapshot now (the processor takes one a day); answers whether one was taken.");

        app.MapGet("/admin/prices", async (ISender sender, CancellationToken ct) => (await sender.Send(new GetPricesQuery(), ct)).ToOkResult())
            .WithName("Storage_GetPrices")
            .WithSummary("The price table: a row per provider kind and tier, the tenant's own over placeholders (marked), per GB and month and per restored GB.");

        app.MapPut("/admin/prices", async (SetPricesRequest r, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetPricesCommand(r.Currency, r.Prices), ct)).ToOkResult())
            .WithName("Storage_SetPrices")
            .WithSummary("Saves rows of the price table (storage.admin); one currency for the whole table.");

        app.MapDelete("/admin/prices/{provider}/{tier}", async (string provider, StorageTier tier, ISender sender, CancellationToken ct) =>
                (await sender.Send(new ResetPriceCommand(provider, tier), ct)).ToOkResult())
            .WithName("Storage_ResetPrice")
            .WithSummary("Puts a provider's tier back to its placeholder price (storage.admin).");

        app.MapGet("/providers/tiers", async (ISender sender, CancellationToken ct) => (await sender.Send(new GetProviderTiersQuery(), ct)).ToOkResult())
            .WithName("Storage_GetProviderTiers")
            .WithSummary("The tiers each kind of provider (Amazon S3, MinIO, other S3-compatible, the local disk) offers: its storage classes, and whether the Deep tier needs a restore.");
    }
}
