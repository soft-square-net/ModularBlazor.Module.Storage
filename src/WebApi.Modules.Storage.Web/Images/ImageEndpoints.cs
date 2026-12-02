using System.Globalization;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;

namespace soft.square.net.WebApi.Modules.Storage.Web.Images;

/// <summary>A focal point: fractions of the upright image (0 to 1); both null puts it back in the centre.</summary>
public sealed record FocalPointRequest(double? X, double? Y);

/// <summary>
/// Image renditions: the info a renderer needs (sizes, focal point, version), the focal point, and the renditions
/// themselves (anonymous, files in public folders):
/// <c>GET /public/{tenant}/{fileId}/{width}x{height}/{slug}.{webp|jpg}?v={version}</c>.
/// </summary>
public static class ImageEndpoints
{
    /// <summary>A year: the URL changes whenever what it shows would.</summary>
    public const string Immutable = "public, max-age=31536000, immutable";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/items/{id:guid}/image", async (Guid id, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetImageInfoQuery(id), ct)).ToOkResult())
            .WithName("Storage_GetImageInfo")
            .WithSummary("An image's upright size, focal point, rendition version and the sizes of each crop (Read data). Path is set when the file is in a public folder.");

        app.MapPut("/items/{id:guid}/image/focal-point", async (Guid id, FocalPointRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetFocalPointCommand(id, request.X, request.Y), ct)).ToOkResult())
            .WithName("Storage_SetFocalPoint")
            .WithSummary("Set the point an image's crops are cut around (Write attributes); its renditions get a new version.");
    }

    public static void MapAnonymous(IEndpointRouteBuilder app)
    {
        app.MapGet("/images/{tenant}/{fileId:guid}", async Task<Results<Ok<ImageInfo>, ProblemHttpResult>> (string tenant, Guid fileId,
                HttpContext http, CancellationToken ct) =>
                await PublicScope.InTenantAsync<Ok<ImageInfo>>(http, tenant, async sender =>
                {
                    var info = await sender.Send(new GetPublicImageInfoQuery(fileId), ct);
                    if (info.IsSuccess) http.Response.Headers.CacheControl = "public, max-age=60"; // the version changes with the focal point
                    return info.ToOkResult();
                }))
            .AllowAnonymous()
            .TenantOptional()
            .WithName("Storage_GetPublicImageInfo")
            .WithSummary("A public image's size, focal point, rendition version and the sizes of each crop (anonymous), for renderers of published pages.");

        // More specific than /public/{tenant}/{fileId}/{**name}: a file's name never holds a "/", so nothing is taken from it.
        app.MapGet("/public/{tenant}/{fileId:guid}/{size:regex(^[0-9]{{1,4}}x[0-9]{{1,4}}$)}/{name}", async (string tenant, Guid fileId, string size,
                string name, string? v, HttpContext http, CancellationToken ct) =>
                await PublicScope.InTenantAsync(http, tenant, async sender =>
                {
                    if (!TryParse(size, name, out var width, out var height, out var format)) return NotFound();
                    var result = await sender.Send(new GetRenditionQuery(fileId, width, height, format, v), ct);
                    if (!result.IsSuccess) return NotFound();
                    var rendition = result.Value;
                    if (!rendition.IsCurrent)
                    {
                        // An old or missing version: the current URL, briefly cached (the version changes again on a new focal point).
                        http.Response.Headers.CacheControl = "public, max-age=60";
                        return TypedResults.Redirect($"{http.Request.PathBase}{http.Request.Path}?v={rendition.Version}");
                    }
                    http.Response.Headers.CacheControl = Immutable;
                    http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    var tag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{rendition.Version}-{width}x{height}-{Renditions.Extension(format)}\"");
                    return TypedResults.Stream(rendition.Content!.Stream, rendition.ContentType, entityTag: tag);
                }))
            .AllowAnonymous()
            .TenantOptional()
            .ExcludeFromDescription()
            .WithName("Storage_GetRendition");
    }

    /// <summary><c>640x360</c> and <c>cairo-metro.webp</c>: the size, and a readable name (<see cref="Renditions.IsSlug"/>) with a format.</summary>
    internal static bool TryParse(string size, string name, out int width, out int height, out RenditionFormat format)
    {
        width = height = 0;
        format = default;
        var x = size.IndexOf('x');
        var dot = name.LastIndexOf('.');
        return x > 0
               && int.TryParse(size.AsSpan(0, x), NumberStyles.None, CultureInfo.InvariantCulture, out width)
               && int.TryParse(size.AsSpan(x + 1), NumberStyles.None, CultureInfo.InvariantCulture, out height)
               && dot > 0
               && Renditions.TryParseExtension(name[(dot + 1)..], out format)
               && Renditions.IsSlug(name[..dot]);
    }

    private static ProblemHttpResult NotFound() => TypedResults.Problem("Not found.", statusCode: StatusCodes.Status404NotFound);
}
