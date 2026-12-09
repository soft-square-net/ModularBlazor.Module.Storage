namespace soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

/// <summary>Readable bytes of a blob. Seekable when the provider allows ranges (the local disk).</summary>
public sealed record BlobContent(Stream Stream, long Length);

/// <summary>
/// Where the bytes live: a folder on disk, or a bucket in S3 / MinIO (one store per location, see <see cref="IBlobStores"/>).
/// Keys come from <c>Blob.NewKey</c> and never change; the tree of folders and files is in the database only. Uploads
/// are written in parts, in order, then completed, which maps to an S3 multipart upload and to a staging file on disk.
/// </summary>
public interface IBlobStore
{
    /// <summary>The smallest part the provider takes (every part but the last): 5 MiB on S3, 1 byte on disk.</summary>
    int MinPartSize { get; }

    /// <summary>Starts an upload; returns the provider's upload id (S3) or null.</summary>
    Task<string?> StartUploadAsync(string key, string contentType, CancellationToken ct);

    /// <summary>Stores part <paramref name="partNumber"/> (1-based) at <paramref name="offset"/>; returns its receipt (an S3 ETag) or null.</summary>
    Task<string?> WritePartAsync(string key, string? uploadId, int partNumber, long offset, Stream data, long length, CancellationToken ct);

    /// <summary>Makes the uploaded parts the blob <paramref name="key"/>.</summary>
    Task CompleteUploadAsync(string key, string? uploadId, IReadOnlyList<string> receipts, long size, CancellationToken ct);

    /// <summary>Drops an unfinished upload's parts.</summary>
    Task AbortUploadAsync(string key, string? uploadId, CancellationToken ct);

    /// <summary>Opens a blob for reading, or null when it does not exist.</summary>
    Task<BlobContent?> OpenAsync(string key, CancellationToken ct);

    /// <summary>
    /// A short-lived URL the browser can download from directly (S3 presigned GET), or null when the provider has none
    /// and the module serves the bytes itself (the local disk).
    /// </summary>
    Task<Uri?> GetDownloadUrlAsync(string key, string fileName, string contentType, bool inline, TimeSpan lifetime, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);

    /// <summary>
    /// Copies the object <paramref name="sourceKey"/> of <paramref name="source"/> to <paramref name="key"/> here without the bytes
    /// passing through the module (S3 CopyObject, a multipart copy above 5 GiB), when both stores are on the same connection;
    /// false (nothing copied) when the provider cannot, and the caller streams instead.
    /// </summary>
    Task<bool> CopyFromAsync(IBlobStore source, string sourceKey, string key, long size, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Asks the provider to make an archived object (S3 GLACIER / DEEP_ARCHIVE) readable for <paramref name="days"/> days. A store whose
    /// objects are always readable (the disk, MinIO, a plain bucket) has nothing to do: the default does nothing, and an object that
    /// is not archived is not an error on S3 either. A restore already under way is not an error.
    /// </summary>
    Task RequestRestoreAsync(string key, int days, Core.RestoreAggregate.RestoreSpeed speed, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Whether the object can be read now, and until when a restored copy stays (see <see cref="ObjectRestore"/>).</summary>
    Task<ObjectRestore> GetRestoreAsync(string key, CancellationToken ct) => Task.FromResult(new ObjectRestore(ObjectRestoreState.NotArchived, null));
}

/// <summary>Where an object stands with respect to restores.</summary>
public enum ObjectRestoreState
{
    /// <summary>Readable at once (not in an archive class, or the provider has none).</summary>
    NotArchived,
    /// <summary>In an archive class and not restored: a read fails until a restore is asked for.</summary>
    Archived,
    /// <summary>The provider is restoring it.</summary>
    InProgress,
    /// <summary>A restored copy can be read until <see cref="ObjectRestore.Until"/>.</summary>
    Restored,
    /// <summary>There is no such object.</summary>
    Missing
}

/// <param name="Until">For <see cref="ObjectRestoreState.Restored"/>: when the temporary copy goes (null when the provider does not say).</param>
public sealed record ObjectRestore(ObjectRestoreState State, DateTimeOffset? Until);
