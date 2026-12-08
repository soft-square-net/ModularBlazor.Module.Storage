using Testcontainers.Minio;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>
/// An S3 server for the tests: the one named by STORAGE_TEST_S3_URL (and its keys) when set, else MinIO in Docker
/// (Testcontainers). Without either, the tests that need it are skipped.
/// </summary>
public sealed class MinioServer : IAsyncLifetime
{
    // minio/minio is no longer published on Docker Hub; pgsty/minio is a community build of the same server.
    public const string Image = "pgsty/minio:RELEASE.2026-08-04T00-00-00Z";
    private MinioContainer? _container;

    public string? Url { get; private set; }
    public string? AccessKey { get; private set; }
    public string? SecretKey { get; private set; }
    public string? Unavailable { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Url = Environment.GetEnvironmentVariable("STORAGE_TEST_S3_URL");
        if (!string.IsNullOrWhiteSpace(Url))
        {
            AccessKey = Environment.GetEnvironmentVariable("STORAGE_TEST_S3_ACCESS_KEY");
            SecretKey = Environment.GetEnvironmentVariable("STORAGE_TEST_S3_SECRET_KEY");
            return;
        }
        try
        {
            _container = new MinioBuilder().WithImage(Image).Build();
            await _container.StartAsync();
            Url = _container.GetConnectionString();
            AccessKey = _container.GetAccessKey();
            SecretKey = _container.GetSecretKey();
        }
        catch (Exception e) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            // Locally without Docker: skip. In CI a missing Docker fails the run instead.
            Url = null;
            Unavailable = $"No S3 server: Docker is not available ({e.GetType().Name}: {e.Message}); or set STORAGE_TEST_S3_URL.";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }

    public void Require()
    {
        if (Url is null) Assert.Skip(Unavailable ?? "No S3 server.");
    }
}
