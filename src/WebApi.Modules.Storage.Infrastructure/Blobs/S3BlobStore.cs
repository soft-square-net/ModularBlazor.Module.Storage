using System.Buffers;
using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;

/// <summary>
/// Blobs as objects in one bucket of S3 or MinIO, at <c>prefix + key</c>. An upload is an S3 multipart upload (each
/// chunk a part, the ETags kept by the session); an empty file is a plain empty object. Downloads are presigned GETs
/// with the file's name and type, so the bytes go from the bucket to the browser; the module's own content endpoint
/// streams the object (without ranges).
/// </summary>
internal sealed class S3BlobStore(IAmazonS3 client, IAmazonS3 presigner, Protocol publicProtocol, string bucket, string prefix,
    bool createBucket, string? storageClass = null) : IBlobStore
{
    public const int S3MinPartSize = 5 * 1024 * 1024;

    private Task? _bucketReady;

    public int MinPartSize => S3MinPartSize;

    internal IAmazonS3 Client => client;

    internal string Bucket => bucket;

    public async Task<string?> StartUploadAsync(string key, string contentType, CancellationToken ct)
    {
        await EnsureBucketAsync(ct);
        var started = await client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = bucket, Key = ObjectKey(key), ContentType = contentType,
            StorageClass = ClassFor(key)
        }, ct);
        return started.UploadId;
    }

    public async Task<string?> WritePartAsync(string key, string? uploadId, int partNumber, long offset, Stream data, long length, CancellationToken ct)
    {
        // The request body is not seekable; a part (a few MiB) is buffered so the SDK knows its length and can retry it.
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, length));
        try
        {
            var read = 0;
            int n;
            while (read < length && (n = await data.ReadAsync(buffer.AsMemory(read, (int)length - read), ct)) > 0) read += n;
            if (read != length) throw new IOException($"The chunk ended after {read} of {length} bytes.");
            using var part = new MemoryStream(buffer, 0, read, writable: false);
            var stored = await client.UploadPartAsync(new UploadPartRequest
            {
                BucketName = bucket, Key = ObjectKey(key), UploadId = Require(uploadId), PartNumber = partNumber, PartSize = length, InputStream = part
            }, ct);
            return stored.ETag;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public async Task CompleteUploadAsync(string key, string? uploadId, IReadOnlyList<string> receipts, long size, CancellationToken ct)
    {
        if (size == 0)
        {
            // S3 needs at least one part; an empty file is an empty object, and the multipart upload is dropped.
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket, Key = ObjectKey(key), InputStream = new MemoryStream([]),
                StorageClass = ClassFor(key)
            }, ct);
            await AbortUploadAsync(key, uploadId, ct);
            return;
        }
        await client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = bucket, Key = ObjectKey(key), UploadId = Require(uploadId),
            PartETags = [.. receipts.Select((etag, i) => new PartETag(i + 1, etag))]
        }, ct);
    }

    public async Task AbortUploadAsync(string key, string? uploadId, CancellationToken ct)
    {
        if (uploadId is null) return;
        try
        {
            await client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = bucket, Key = ObjectKey(key), UploadId = uploadId }, ct);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) { } // already gone
    }

    public async Task<BlobContent?> OpenAsync(string key, CancellationToken ct)
    {
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = ObjectKey(key) }, ct);
            return new BlobContent(response.ResponseStream, response.ContentLength);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task<Uri?> GetDownloadUrlAsync(string key, string fileName, string contentType, bool inline, TimeSpan lifetime, CancellationToken ct)
    {
        var url = await presigner.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = ObjectKey(key),
            Verb = HttpVerb.GET,
            Protocol = publicProtocol,
            Expires = DateTime.UtcNow + lifetime,
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
                ContentType = contentType,
                ContentDisposition = ContentDisposition(fileName, inline)
            }
        });
        return new Uri(url);
    }

    /// <summary>The largest object one CopyObject call copies (5 GiB); bigger ones are copied part by part. Settable for tests.</summary>
    internal static long MaxSingleCopy { get; set; } = 5L * 1024 * 1024 * 1024;

    /// <summary>The size of the parts of a multipart copy (S3: 5 MiB to 5 GiB; the last may be smaller). Settable for tests.</summary>
    internal static long CopyPartSize { get; set; } = 512L * 1024 * 1024;

    public async Task<bool> CopyFromAsync(IBlobStore source, string sourceKey, string key, long size, CancellationToken ct)
    {
        // The same client means the same connection (the stores of one connection share it): the provider can copy inside itself.
        if (source is not S3BlobStore other || !ReferenceEquals(other.Client, client)) return false;
        await EnsureBucketAsync(ct);
        var sourceObject = other.ObjectKey(sourceKey);
        var target = ObjectKey(key);
        var storage = ClassFor(key);
        if (size <= MaxSingleCopy)
        {
            await client.CopyObjectAsync(new CopyObjectRequest
            {
                SourceBucket = other.Bucket, SourceKey = sourceObject, DestinationBucket = bucket, DestinationKey = target, StorageClass = storage
            }, ct);
            return true;
        }

        var upload = await client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = target, StorageClass = storage }, ct);
        try
        {
            var parts = new List<PartETag>();
            var partSize = Math.Max(CopyPartSize, S3MinPartSize);
            for (long start = 0, number = 1; start < size; start += partSize, number++)
            {
                var end = Math.Min(start + partSize, size) - 1;
                var copied = await client.CopyPartAsync(new CopyPartRequest
                {
                    SourceBucket = other.Bucket, SourceKey = sourceObject, DestinationBucket = bucket, DestinationKey = target,
                    UploadId = upload.UploadId, PartNumber = (int)number, FirstByte = start, LastByte = end
                }, ct);
                parts.Add(new PartETag((int)number, copied.ETag));
            }
            await client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest { BucketName = bucket, Key = target, UploadId = upload.UploadId, PartETags = parts }, ct);
            return true;
        }
        catch
        {
            try { await client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = bucket, Key = target, UploadId = upload.UploadId }, CancellationToken.None); }
            catch { /* the provider's own leftovers sweep */ }
            throw;
        }
    }

    /// <summary>
    /// The storage class of a new object. Thumbnails stay in the bucket's default class when the connection's class is an archive
    /// one (GLACIER, DEEP_ARCHIVE): they are small, shown all the time, and cannot be restored for every list view.
    /// </summary>
    private S3StorageClass? ClassFor(string key)
    {
        if (storageClass is null) return null;
        if (ProviderTiers.ClassNeedsRestore(storageClass) && key.EndsWith(".thumb.webp", StringComparison.Ordinal)) return null;
        return S3StorageClass.FindValue(storageClass);
    }

    public async Task RequestRestoreAsync(string key, int days, RestoreSpeed speed, CancellationToken ct)
    {
        try
        {
            await client.RestoreObjectAsync(new RestoreObjectRequest
            {
                BucketName = bucket, Key = ObjectKey(key), Days = days,
                Tier = speed switch { RestoreSpeed.Bulk => GlacierJobTier.Bulk, RestoreSpeed.Expedited => GlacierJobTier.Expedited, _ => GlacierJobTier.Standard }
            }, ct);
        }
        // Already restoring or restored, or not in an archive class at all (MinIO, a plain bucket): nothing to ask for.
        catch (AmazonS3Exception e) when (e.ErrorCode is "RestoreAlreadyInProgress" or "InvalidObjectState" or "NotImplemented" or "MethodNotAllowed" || e.StatusCode == HttpStatusCode.NotImplemented) { }
    }

    public async Task<ObjectRestore> GetRestoreAsync(string key, CancellationToken ct)
    {
        try
        {
            var head = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = ObjectKey(key) }, ct);
            var archived = head.StorageClass is { } c && (c == S3StorageClass.Glacier || c == S3StorageClass.DeepArchive);
            if (!archived) return new ObjectRestore(ObjectRestoreState.NotArchived, null);
            if (head.RestoreInProgress == true) return new ObjectRestore(ObjectRestoreState.InProgress, null);
            if (head.RestoreExpiration is { } until) return new ObjectRestore(ObjectRestoreState.Restored, new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)));
            return new ObjectRestore(ObjectRestoreState.Archived, null);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) { return new ObjectRestore(ObjectRestoreState.Missing, null); }
    }

    public async Task DeleteAsync(string key, CancellationToken ct) =>
        await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = ObjectKey(key) }, ct);

    private string ObjectKey(string key) => prefix + BlobKeys.Require(key);

    private static string Require(string? uploadId) =>
        string.IsNullOrEmpty(uploadId) ? throw new ArgumentException("The upload has no S3 upload id.", nameof(uploadId)) : uploadId;

    /// <summary>attachment or inline, with an ASCII name for old clients and the real one (RFC 5987) for the rest.</summary>
    internal static string ContentDisposition(string fileName, bool inline)
    {
        var ascii = new StringBuilder(fileName.Length);
        foreach (var c in fileName) ascii.Append(c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_');
        return $"{(inline ? "inline" : "attachment")}; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    private Task EnsureBucketAsync(CancellationToken ct)
    {
        if (!createBucket) return Task.CompletedTask;
        var ready = _bucketReady ??= CreateBucketAsync();
        if (ready.IsFaulted) _bucketReady = null; // try again next time
        return ready.WaitAsync(ct);
    }

    private async Task CreateBucketAsync()
    {
        try { await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket }); }
        catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists") { }
    }
}
