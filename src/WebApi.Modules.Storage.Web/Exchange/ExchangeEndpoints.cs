using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;

namespace soft.square.net.WebApi.Modules.Storage.Web.Exchange;

/// <summary>Asks for a ticket for a file; the lifetime is capped by <c>Storage:Exchange:MaxTicketLifetime</c>.</summary>
public sealed record CreateExportTicketRequest(int? Version, string? ForTenant, TimeSpan? Lifetime);

/// <summary>A ticket from another tenant (or this one), the folder it lands in, and what to do when the name is taken.</summary>
public sealed record StartImportRequest(string Ticket, Guid FolderId, string? Name, NameConflict Conflict = NameConflict.KeepBoth);

/// <summary>
/// Moving files between tenants: a file's export ticket (a signed, expiring, single-use grant), and the import by ticket,
/// a job the processor runs (a server-side copy when both sides share a connection, otherwise a streamed copy).
/// </summary>
public static class ExchangeEndpoints
{
    /// <summary>Starting an import and reading it: Storage users, and <c>storage.archive-write</c> into a collection (the use case checks the folder).</summary>
    public static void MapImports(IEndpointRouteBuilder app)
    {
        app.MapPost("/imports", async (StartImportRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new StartImportCommand(request.Ticket, request.FolderId, request.Name, request.Conflict), ct)).ToOkResult())
            .WithName("Storage_StartImport")
            .WithSummary("Import a file by ticket into a folder: checks the ticket, reserves the quota and queues the copy.");

        app.MapGet("/imports/{id:guid}", async (Guid id, ISender sender, CancellationToken ct) => (await sender.Send(new GetImportQuery(id), ct)).ToOkResult())
            .WithName("Storage_GetImport")
            .WithSummary("An import's state: pending, running, completed (with the new file) or failed (with why).");
    }

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/imports", async (int? take, ISender sender, CancellationToken ct) => (await sender.Send(new ListImportsQuery(take ?? 50), ct)).ToOkResult())
            .WithName("Storage_ListImports")
            .WithSummary("The tenant's recent imports, newest first.");
    }

    /// <summary>The export ticket: for Storage users and for <c>storage.archive-read</c> (Archiving's service client); the use case checks the file.</summary>
    public static void MapExportTicket(IEndpointRouteBuilder app)
    {
        app.MapPost("/items/{id:guid}/export-ticket", async (Guid id, CreateExportTicketRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new CreateExportTicketCommand(id, request.Version, request.ForTenant, request.Lifetime), ct)).ToOkResult())
            .WithName("Storage_CreateExportTicket")
            .WithSummary("A signed, expiring, single-use ticket to import a clean file's version (with its SHA-256) into another tenant.");
    }
}
