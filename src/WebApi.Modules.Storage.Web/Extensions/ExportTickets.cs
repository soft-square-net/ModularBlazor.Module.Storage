using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;

namespace soft.square.net.WebApi.Modules.Storage.Web.Extensions;

/// <summary>
/// Export tickets: the ticket data as JSON, protected with Data Protection (the replicas share the keys) under a purpose
/// of their own, so no other token of the module opens one. The expiry is inside the data, checked by the importer.
/// </summary>
internal sealed class ExportTickets(IDataProtectionProvider protection) : IExportTickets
{
    private readonly IDataProtector _protector = protection.CreateProtector("soft.square.net.storage.export-tickets.v1");

    public string Protect(ExportTicketData data) => _protector.Protect(JsonSerializer.Serialize(data));

    public ExportTicketData? Unprotect(string ticket)
    {
        try { return JsonSerializer.Deserialize<ExportTicketData>(_protector.Unprotect(ticket)); }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
        catch (FormatException) { return null; }
    }
}
