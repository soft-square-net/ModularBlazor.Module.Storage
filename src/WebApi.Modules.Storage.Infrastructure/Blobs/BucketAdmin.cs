using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using Ardalis.Result;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;

/// <summary>
/// Buckets on the configured connections: S3 ones through the AWS S3 SDK (Amazon S3, MinIO and other S3 servers), Folder
/// (Local) ones as sub-folders of their root. A client per call: the admin pages are rare, and nothing is kept that a
/// changed setting would leave stale. Errors of the server are answered as results (never thrown at the caller), with
/// its own message, which never holds the secret.
/// </summary>
internal sealed class BucketAdmin(IOptions<LocalBlobOptions> local, IOptions<BlobConnectionsOptions> connections) : IBucketAdmin
{
    /// <summary>CORS preflight answers are cached by browsers this long.</summary>
    public const int CorsMaxAgeSeconds = 3600;

    public IReadOnlyList<ConnectionDto> Connections()
    {
        var list = new List<ConnectionDto>
        {
            new(BlobLocations.LocalDisk, "Disk", null, null, null, false, null, false, false, null, local.Value.ResolvedRoot)
        };
        foreach (var (name, c) in connections.Value.Connections.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (name.Equals(BlobLocations.LocalDisk, StringComparison.OrdinalIgnoreCase)) continue; // reserved for the disk
            list.Add(c.Kind == BlobConnectionKind.Local
                ? new ConnectionDto(name, "Folder", null, null, null, false, null, false, false, null, c.Root)
                : new ConnectionDto(name, "S3", Blank(c.ServiceUrl), Blank(c.Region) ?? (Blank(c.ServiceUrl) is null ? "us-east-1" : null),
                    Blank(c.PublicUrl), c.ForcePathStyle, Mask(c.AccessKey), !string.IsNullOrEmpty(c.SecretKey), c.CreateBucket, Blank(c.StorageClass), null));
        }
        return list;
    }

    /// <summary>An access key with all but its last four characters hidden (an AWS key id is not a secret, but needs no showing).</summary>
    internal static string? Mask(string? accessKey)
    {
        if (string.IsNullOrWhiteSpace(accessKey)) return null;
        var key = accessKey.Trim();
        return key.Length <= 4 ? new string('•', key.Length) : new string('•', Math.Min(8, key.Length - 4)) + key[^4..];
    }

    public async Task<Result<ConnectionTestDto>> TestAsync(string connection, CancellationToken ct)
    {
        var found = Find(connection);
        if (found.Error is { } missing) return Result<ConnectionTestDto>.NotFound(missing);
        var watch = Stopwatch.StartNew();
        try
        {
            if (found.Options is not { Kind: BlobConnectionKind.S3 } s3)
            {
                var root = Root(found);
                var exists = Directory.Exists(root);
                if (exists)
                {
                    // Can the module write there? A file in and out, as a real blob would.
                    var probe = Path.Combine(root, $".probe-{Guid.NewGuid():N}");
                    await File.WriteAllTextAsync(probe, "ok", ct);
                    File.Delete(probe);
                }
                return new ConnectionTestDto(found.Name, exists, watch.ElapsedMilliseconds,
                    exists ? $"The folder {root} is there and writable." : $"The folder {root} does not exist.",
                    exists ? Directory.GetDirectories(root).Count(d => !Path.GetFileName(d).StartsWith('.')) : null);
            }
            using var client = BlobStores.Client(s3, s3.ServiceUrl);
            var buckets = await client.ListBucketsAsync(new ListBucketsRequest(), ct);
            return new ConnectionTestDto(found.Name, true, watch.ElapsedMilliseconds, "The server answered.", buckets.Buckets?.Count ?? 0);
        }
        catch (Exception e) when (e is AmazonS3Exception or Amazon.Runtime.AmazonServiceException or HttpRequestException or IOException or UnauthorizedAccessException
                                      or Amazon.Runtime.AmazonClientException)
        {
            return new ConnectionTestDto(found.Name, false, watch.ElapsedMilliseconds, Describe(e), null);
        }
    }

    public Task<Result<IReadOnlyList<(string Name, DateTimeOffset? CreatedAt)>>> ListAsync(string connection, CancellationToken ct) =>
        RunAsync<IReadOnlyList<(string, DateTimeOffset?)>>(connection, null,
            folder: root => Directory.Exists(root)
                ? Directory.GetDirectories(root).Select(d => new DirectoryInfo(d)).Where(d => !d.Name.StartsWith('.'))
                    .Select(d => (d.Name, (DateTimeOffset?)new DateTimeOffset(d.CreationTimeUtc, TimeSpan.Zero))).ToList()
                : [],
            s3: async client =>
            {
                var response = await client.ListBucketsAsync(new ListBucketsRequest(), ct);
                return (response.Buckets ?? []).Select(b => (b.BucketName,
                    b.CreationDate is { } at ? (DateTimeOffset?)new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null)).ToList();
            });

    public Task<Result<bool>> ExistsAsync(string connection, string bucket, CancellationToken ct) =>
        RunAsync(connection, bucket,
            folder: root => Directory.Exists(Path.Combine(root, bucket)),
            s3: client => AmazonS3Util.DoesS3BucketExistV2Async(client, bucket));

    public async Task<Result> CreateAsync(string connection, string bucket, CancellationToken ct)
    {
        var found = Find(connection);
        var done = await RunAsync(connection, bucket,
            folder: root =>
            {
                var path = Path.Combine(root, bucket);
                if (Directory.Exists(path)) return false;
                Directory.CreateDirectory(path);
                return true;
            },
            s3: async client =>
            {
                if (await AmazonS3Util.DoesS3BucketExistV2Async(client, bucket)) return false;
                var request = new PutBucketRequest { BucketName = bucket, UseClientRegion = true };
                await client.PutBucketAsync(request, ct);
                return true;
            });
        if (!done.IsSuccess) return Failed(done);
        return done.Value ? Result.Success() : Result.Conflict($"The bucket '{bucket}' already exists on '{found.Name}'.");
    }

    public async Task<Result> DeleteAsync(string connection, string bucket, CancellationToken ct)
    {
        var done = await RunAsync(connection, bucket,
            folder: root =>
            {
                var path = Path.Combine(root, bucket);
                if (!Directory.Exists(path)) return "missing";
                if (Directory.EnumerateFileSystemEntries(path).Any()) return "not empty";
                Directory.Delete(path);
                return "";
            },
            s3: async client =>
            {
                if (!await AmazonS3Util.DoesS3BucketExistV2Async(client, bucket)) return "missing";
                var objects = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, MaxKeys = 1 }, ct);
                if (objects.KeyCount is > 0 || objects.S3Objects is { Count: > 0 }) return "not empty";
                var uploads = await client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket, MaxUploads = 1 }, ct);
                if (uploads.MultipartUploads is { Count: > 0 }) return "uploads";
                await client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = bucket }, ct);
                return "";
            });
        if (!done.IsSuccess) return Failed(done);
        return done.Value switch
        {
            "" => Result.Success(),
            "missing" => Result.NotFound($"There is no bucket '{bucket}' on '{connection}'."),
            "uploads" => Result.Conflict($"The bucket '{bucket}' has unfinished uploads: wait for them to finish or expire, then delete it."),
            _ => Result.Conflict($"The bucket '{bucket}' is not empty: only an empty bucket is deleted here.")
        };
    }

    public Task<Result<BucketAccessDto>> GetAccessAsync(string connection, string bucket, CancellationToken ct) =>
        RunAsync(connection, bucket,
            folder: _ => throw new NotSupportedException(),
            s3: async client =>
            {
                if (!await AmazonS3Util.DoesS3BucketExistV2Async(client, bucket)) throw new BucketMissingException(bucket);
                string? policy = null;
                try { policy = PolicyText((await client.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = bucket }, ct)).Policy); }
                catch (AmazonS3Exception e) when (e.ErrorCode is "NoSuchBucketPolicy" || e.StatusCode == HttpStatusCode.NotFound) { }
                var (access, anonymous) = Classify(policy, bucket);
                var corsSupported = true;
                IReadOnlyList<string> origins = [];
                try
                {
                    var cors = await client.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = bucket }, ct);
                    origins = (cors.Configuration?.Rules ?? []).SelectMany(r => r.AllowedOrigins ?? []).Distinct().ToList();
                }
                catch (AmazonS3Exception e) when (e.ErrorCode is "NoSuchCORSConfiguration") { }
                catch (AmazonS3Exception e) when (IsNotImplemented(e)) { corsSupported = false; }
                return new BucketAccessDto(connection, bucket, access, anonymous, policy, corsSupported, origins);
            });

    public async Task<Result> SetPublicReadAsync(string connection, string bucket, bool publicRead, CancellationToken ct) =>
        Failed(await RunAsync(connection, bucket,
            folder: _ => throw new NotSupportedException(),
            s3: async client =>
            {
                if (!await AmazonS3Util.DoesS3BucketExistV2Async(client, bucket)) throw new BucketMissingException(bucket);
                if (publicRead) await client.PutBucketPolicyAsync(new PutBucketPolicyRequest { BucketName = bucket, Policy = PublicReadPolicy(bucket) }, ct);
                else await client.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = bucket }, ct);
                return true;
            }), allowOk: true);

    public async Task<Result> SetCorsAsync(string connection, string bucket, IReadOnlyList<string> origins, CancellationToken ct) =>
        Failed(await RunAsync(connection, bucket,
            folder: _ => throw new NotSupportedException(),
            s3: async client =>
            {
                if (!await AmazonS3Util.DoesS3BucketExistV2Async(client, bucket)) throw new BucketMissingException(bucket);
                if (origins.Count == 0)
                {
                    await client.DeleteCORSConfigurationAsync(new DeleteCORSConfigurationRequest { BucketName = bucket }, ct);
                    return true;
                }
                await client.PutCORSConfigurationAsync(new PutCORSConfigurationRequest
                {
                    BucketName = bucket,
                    Configuration = new CORSConfiguration
                    {
                        Rules =
                        [
                            new CORSRule
                            {
                                Id = "modularblazor-storage",
                                AllowedMethods = ["GET", "HEAD"],
                                AllowedOrigins = [.. origins],
                                AllowedHeaders = ["*"],
                                ExposeHeaders = ["Content-Length", "Content-Type", "Content-Disposition", "ETag", "Accept-Ranges", "Content-Range"],
                                MaxAgeSeconds = CorsMaxAgeSeconds
                            }
                        ]
                    }
                }, ct);
                return true;
            }), allowOk: true);

    /// <summary>Anyone may read every object of the bucket, and do nothing else.</summary>
    internal static string PublicReadPolicy(string bucket) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = new[]
        {
            new { Sid = "PublicRead", Effect = "Allow", Principal = new { AWS = new[] { "*" } }, Action = new[] { "s3:GetObject" },
                  Resource = new[] { $"arn:aws:s3:::{bucket}/*" } }
        }
    });

    /// <summary>
    /// What a policy allows: none is <see cref="BucketAccess.Private"/>; only "anyone may s3:GetObject" (in any spelling
    /// the server returns it) is <see cref="BucketAccess.PublicRead"/>; anything else is <see cref="BucketAccess.Custom"/>.
    /// <c>Anonymous</c>: some statement allows "*" anything.
    /// </summary>
    internal static (BucketAccess Access, bool Anonymous) Classify(string? policy, string bucket)
    {
        if (string.IsNullOrWhiteSpace(policy)) return (BucketAccess.Private, false);
        try
        {
            using var doc = JsonDocument.Parse(policy);
            var statements = doc.RootElement.TryGetProperty("Statement", out var s)
                ? s.ValueKind == JsonValueKind.Array ? s.EnumerateArray().ToList() : [s]
                : [];
            if (statements.Count == 0) return (BucketAccess.Private, false);
            var anonymous = false;
            var onlyPublicRead = true;
            foreach (var statement in statements)
            {
                var allow = Strings(statement, "Effect").Any(e => e.Equals("Allow", StringComparison.OrdinalIgnoreCase));
                var everyone = statement.TryGetProperty("Principal", out var principal) && (principal.ValueKind == JsonValueKind.String
                    ? principal.GetString() == "*"
                    : Strings(principal, "AWS").Contains("*"));
                var actions = Strings(statement, "Action").ToList();
                var resources = Strings(statement, "Resource").ToList();
                if (allow && everyone) anonymous = true;
                var isPublicRead = allow && everyone && !statement.TryGetProperty("Condition", out _)
                    && actions.Count > 0 && actions.All(a => a.Equals("s3:GetObject", StringComparison.OrdinalIgnoreCase))
                    && resources.Count > 0 && resources.All(r => r == $"arn:aws:s3:::{bucket}/*");
                onlyPublicRead &= isPublicRead;
            }
            return (onlyPublicRead ? BucketAccess.PublicRead : BucketAccess.Custom, anonymous);
        }
        catch (JsonException)
        {
            return (BucketAccess.Custom, false);
        }
    }

    /// <summary>
    /// The policy the server returned. The SDK hands over the body of a 404 as the policy (MinIO answers a bucket without
    /// one with an XML NoSuchBucketPolicy error): that is no policy; another error body is passed on as one.
    /// </summary>
    internal static string? PolicyText(string? body)
    {
        var text = Blank(body);
        if (text is null || !text.StartsWith('<')) return text;
        if (text.Contains("<Code>NoSuchBucketPolicy</Code>", StringComparison.Ordinal)) return null;
        throw new AmazonS3Exception($"The server answered the policy request with an error: {text}");
    }

    private static IEnumerable<string> Strings(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) yield break;
        if (value.ValueKind == JsonValueKind.String) yield return value.GetString()!;
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) yield return item.GetString()!;
    }

    private sealed record Found(string Name, BlobConnectionOptions? Options, string? Error);

    private Found Find(string connection)
    {
        var name = (connection ?? "").Trim();
        if (name.Equals(BlobLocations.LocalDisk, StringComparison.OrdinalIgnoreCase)) return new Found(BlobLocations.LocalDisk, null, null);
        return connections.Value.Connections.FirstOrDefault(c => c.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Value: { } options } pair
            ? new Found(pair.Key, options, null)
            : new Found(name, null, $"The connection '{name}' is not configured (Storage:Connections:{name}).");
    }

    private string Root(Found found) => found.Options is null ? local.Value.ResolvedRoot : found.Options.Root ?? "";

    private async Task<Result<T>> RunAsync<T>(string connection, string? bucket, Func<string, T> folder, Func<AmazonS3Client, Task<T>> s3)
    {
        var found = Find(connection);
        if (found.Error is { } missing) return Result<T>.NotFound(missing);
        if (bucket is not null && BucketNames.Problem(bucket) is { } problem) return Result<T>.Invalid(new ValidationError(problem));
        try
        {
            if (found.Options is { Kind: BlobConnectionKind.S3 } options)
            {
                using var client = BlobStores.Client(options, options.ServiceUrl);
                return await s3(client);
            }
            if (found.Options is null) return Result<T>.Invalid(new ValidationError("The module's own disk has no buckets."));
            if (string.IsNullOrWhiteSpace(found.Options.Root)) return Result<T>.Invalid(new ValidationError($"The connection '{found.Name}' needs a Root folder."));
            return folder(found.Options.Root);
        }
        catch (NotSupportedException)
        {
            return Result<T>.Invalid(new ValidationError("A folder connection has no bucket policy or CORS: the module serves its files itself."));
        }
        catch (BucketMissingException e)
        {
            return Result<T>.NotFound(e.Message);
        }
        catch (AmazonS3Exception e) when (IsNotImplemented(e))
        {
            return Result<T>.Invalid(new ValidationError($"The server does not support this ({e.ErrorCode}). MinIO sets CORS for the whole server (MINIO_API_CORS_ALLOW_ORIGIN)."));
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.Forbidden)
        {
            return Result<T>.Forbidden($"The server refused the connection's keys: {Describe(e)}");
        }
        catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyExists" or "BucketAlreadyOwnedByYou" or "BucketNotEmpty" || e.StatusCode is HttpStatusCode.Conflict)
        {
            return Result<T>.Conflict(Describe(e));
        }
        catch (Exception e) when (e is Amazon.Runtime.AmazonServiceException or Amazon.Runtime.AmazonClientException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            return Result<T>.Error(new ErrorList([Describe(e)]));
        }
    }

    private static bool IsNotImplemented(AmazonS3Exception e) =>
        e.StatusCode == HttpStatusCode.NotImplemented || e.ErrorCode is "NotImplemented" or "NotImplementedException";

    private static Result Failed<T>(Result<T> result, bool allowOk = false) => result.Status switch
    {
        ResultStatus.Ok when allowOk => Result.Success(),
        ResultStatus.NotFound => Result.NotFound([.. result.Errors]),
        ResultStatus.Invalid => Result.Invalid([.. result.ValidationErrors]),
        ResultStatus.Forbidden => Result.Forbidden([.. result.Errors]),
        ResultStatus.Conflict => Result.Conflict([.. result.Errors]),
        ResultStatus.Ok => throw new InvalidOperationException("Only a failed result converts."),
        _ => Result.Error(new ErrorList([.. result.Errors]))
    };

    private static string Describe(Exception e) => e switch
    {
        AmazonS3Exception s3 when !string.IsNullOrEmpty(s3.ErrorCode) => $"{s3.ErrorCode}: {s3.Message}",
        _ when e.InnerException is HttpRequestException inner => inner.Message,
        _ => e.Message
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class BucketMissingException(string bucket) : Exception($"There is no bucket '{bucket}'.");
}
