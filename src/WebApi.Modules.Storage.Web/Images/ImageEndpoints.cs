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
/// <c>GET /public/{tenant}/{fileId}/{width}x{height}/{slug}.{webp|jpg}?v={version}</c>, and a pinned version's
/// <c>GET /public/{tenant}/{fileId}/v{n}/{width}x{height}/{slug}.{webp|jpg}?v={version}</c> (MD2: what a published post
/// shows, for as long as a hold pins that version; see <see cref="PinnedVersions"/>).
/// </summary>
public static class ImageEndpoints
{
    /// <summary>A year: the URL changes whenever what it shows would.</summary>
    public const string Immutable = "public, max-age=31536000, immutable";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/items/{id:guid}/image", async (Guid id, int? fileVersion, ISender sender, CancellationToken ct) =>
                (await sender.Send(new GetImageInfoQuery(id, fileVersion), ct)).ToOkResult())
            .WithName("Storage_GetImageInfo")
            .WithSummary("An image's upright size, focal point, rendition version and the sizes of each crop (Read data), of the current version or of fileVersion. Path is set when the file is in a public folder (a pinned version's path ends in /v{n}, only while a hold pins it).");

        app.MapPut("/items/{id:guid}/image/focal-point", async (Guid id, FocalPointRequest request, ISender sender, CancellationToken ct) =>
                (await sender.Send(new SetFocalPointCommand(id, request.X, request.Y), ct)).ToOkResult())
            .WithName("Storage_SetFocalPoint")
            .WithSummary("Set the point an image's crops are cut around (Write attributes); its renditions get a new version.");
    }

    public static void MapAnonymous(IEndpointRouteBuilder app)
    {
        app.MapGet("/images/{tenant}/{fileId:guid}", async Task<Results<Ok<ImageInfo>, ProblemHttpResult>> (string tenant, Guid fileId,
                int? fileVersion, HttpContext http, CancellationToken ct) =>
                await PublicScope.InTenantAsync<Ok<ImageInfo>>(http, tenant, async sender =>
                {
                    var info = await sender.Send(new GetPublicImageInfoQuery(fileId, fileVersion), ct);
                    if (info.IsSuccess) http.Response.Headers.CacheControl = "public, max-age=60"; // the version changes with the focal point
                    return info.ToOkResult();
                }))
            .AllowAnonymous()
            .TenantOptional()
            .WithName("Storage_GetPublicImageInfo")
            .WithSummary("A public image's size, focal point, rendition version and the sizes of each crop (anonymous), for renderers of published pages; with fileVersion, that version while a hold pins it (its path ends in /v{n}), else the current one.");

        // More specific than /public/{tenant}/{fileId}/{**name}: a file's name never holds a "/", so nothing is taken from it.
        app.MapGet("/public/{tenant}/{fileId:guid}/{size:regex(^[0-9]{{1,4}}x[0-9]{{1,4}}$)}/{name}", async (string tenant, Guid fileId, string size,
                string name, string? v, HttpContext http, CancellationToken ct) =>
                await PublicScope.InTenantAsync(http, tenant, sender => RenditionAsync(sender, http, fileId, null, size, name, v, ct)))
            .AllowAnonymous()
            .TenantOptional()
            .ExcludeFromDescription()
            .WithName("Storage_GetRendition");

        // A pinned version's renditions: /public/{tenant}/{fileId}/v3/640x360/{slug}.webp?v=...
        app.MapGet("/public/{tenant}/{fileId:guid}/{pin:regex(^v[0-9]{{1,6}}$)}/{size:regex(^[0-9]{{1,4}}x[0-9]{{1,4}}$)}/{name}", async (string tenant,
                Guid fileId, string pin, string size, string name, string? v, HttpContext http, CancellationToken ct) =>
                await PublicScope.InTenantAsync(http, tenant, sender =>
                    PinnedVersions.TryParse(pin, out var number)
                        ? RenditionAsync(sender, http, fileId, number, size, name, v, ct)
                        : Task.FromResult<IResult>(NotFound())))
            .AllowAnonymous()
            .TenantOptional()
            .ExcludeFromDescription()
            .WithName("Storage_GetPinnedRendition");
    }

    private static async Task<IResult> RenditionAsync(ISender sender, HttpContext http, Guid fileId, int? pinned, string size, string name, string? v,
        CancellationToken ct)
    {
        if (!TryParse(size, name, out var width, out var height, out var format)) return NotFound();
        var result = await sender.Send(new GetRenditionQuery(fileId, width, height, format, v, pinned), ct);
        if (!result.IsSuccess) return Gone.Is(result) ? result.ToProblem() : NotFound();
        var rendition = result.Value;
        if (!rendition.IsCurrent)
        {
            // An old or missing version (the same URL with the right one), or a file version nobody pins any more (the
            // file's current URL): briefly cached, since the version changes again on a new focal point or a new pin.
            http.Response.Headers.CacheControl = "public, max-age=60";
            var path = rendition.Unpinned ? UnpinnedPath(http.Request.Path.Value ?? "") : http.Request.Path.Value;
            return TypedResults.Redirect($"{http.Request.PathBase}{path}?v={rendition.Version}");
        }
        http.Response.Headers.CacheControl = Immutable;
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var tag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
            $"\"{rendition.Version}-{width}x{height}-{Renditions.Extension(format)}\"");
        return TypedResults.Stream(rendition.Content!.Stream, rendition.ContentType, entityTag: tag);
    }

    /// <summary><c>.../{fileId}/v3/640x360/x.webp</c> without the version segment: <c>.../{fileId}/640x360/x.webp</c>.</summary>
    internal static string UnpinnedPath(string path)
    {
        var parts = path.Split('/');
        // .../{fileId}/v{n}/{size}/{name}: the version is the third segment from the end.
        if (parts.Length >= 4 && PinnedVersions.TryParse(parts[^3], out _))
            return string.Join('/', parts[..^3].Concat(parts[^2..]));
        return path;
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
