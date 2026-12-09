using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Buckets;

/// <summary>A blob store in memory that can lose, shorten or damage what it keeps, to see what the mover does about it.</summary>
public sealed class MemoryBlobStore : IBlobStore
{
    public Dictionary<string, byte[]> Blobs { get; } = [];
    public List<string> Deleted { get; } = [];
    /// <summary>Reading back gives these bytes instead (a damaged copy).</summary>
    public Func<string, byte[], byte[]>? OnRead { get; set; }
    /// <summary>Every write fails (the bucket is gone, the server is down).</summary>
    public bool FailWrites { get; set; }

    public int MinPartSize => 1;

    public Task<string?> StartUploadAsync(string key, string contentType, CancellationToken ct) =>
        FailWrites ? throw new IOException("The store is down.") : Task.FromResult<string?>(null);

    public async Task<string?> WritePartAsync(string key, string? uploadId, int partNumber, long offset, Stream data, long length, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        await data.CopyToAsync(copy, ct);
        Blobs[key] = copy.ToArray();
        return null;
    }

    public Task CompleteUploadAsync(string key, string? uploadId, IReadOnlyList<string> receipts, long size, CancellationToken ct) => Task.CompletedTask;

    public Task AbortUploadAsync(string key, string? uploadId, CancellationToken ct) => Task.CompletedTask;

    public Task<BlobContent?> OpenAsync(string key, CancellationToken ct)
    {
        if (!Blobs.TryGetValue(key, out var bytes)) return Task.FromResult<BlobContent?>(null);
        var read = OnRead is null ? bytes : OnRead(key, bytes);
        return Task.FromResult<BlobContent?>(new BlobContent(new MemoryStream(read, writable: false), read.Length));
    }

    public Task<Uri?> GetDownloadUrlAsync(string key, string fileName, string contentType, bool inline, TimeSpan lifetime, CancellationToken ct) =>
        Task.FromResult<Uri?>(null);

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        Deleted.Add(key);
        Blobs.Remove(key);
        return Task.CompletedTask;
    }
}
