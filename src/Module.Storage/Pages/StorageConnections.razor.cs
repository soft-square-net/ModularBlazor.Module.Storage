using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.Localization;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Pages;

/// <summary>A tenant's own S3 connections: add, test, create a bucket, attach to a tier, replace keys, delete.</summary>
public partial class StorageConnections : ComponentBase
{
    [Inject] private IHttpClientFactory HttpClients { get; set; } = default!;
    [Inject] private IStringLocalizerFactory Texts { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    private IStringLocalizer? _l;
    private IStringLocalizer L => _l ??= Texts.Create(GetType());
    private StorageClient Api => StorageUi.Api(HttpClients);

    private IReadOnlyList<ConnectionDto>? _connections;
    private IReadOnlyList<BucketDto>? _buckets;
    private ConnectionDto? _existing, _deleting, _rotating;
    private ConnectionProbeDto? _probe;
    private BucketCreatedDto? _created;
    private int _step;
    private bool _busy;
    private string? _error, _status, _dialogError;

    private string? _name, _connectionName, _serviceUrl, _region, _publicUrl, _roleArn, _externalId, _bucket, _newBucket, _kmsKey, _tags, _prefix;
    private string? _accessKey, _secretKey, _adminAccessKey, _adminSecretKey;
    private ConnectionProvider _provider = ConnectionProvider.AwsS3;
    private CredentialMode _mode = CredentialMode.Keys;
    private BucketEncryption _encryption = BucketEncryption.S3;
    private StorageTier _tier = StorageTier.Hot;
    private bool _pathStyle = true, _versioning = true, _objectLock;
    private int? _lockDays;

    /// <summary>The wizard's steps, by the number in <c>_step</c> (1-based); the texts are translation keys.</summary>
    private static readonly string[] StepNames = ["Connection", "Test", "Bucket", "Attach"];

    private bool IsAws => (_existing?.Provider.ToString() ?? _provider.ToString()) == nameof(ConnectionProvider.AwsS3);

    /// <summary>The bucket CORS rule that lets pages of this site read files straight from the bucket.</summary>
    private string CorsRule => $$"""
        [
          {
            "AllowedOrigins": ["{{new Uri(Navigation.BaseUri).GetLeftPart(UriPartial.Authority)}}"],
            "AllowedMethods": ["GET", "HEAD"],
            "AllowedHeaders": ["*"]
          }
        ]
        """;

    /// <summary>The host of the bucket's download links: what another organisation's import must be allowed to fetch from.</summary>
    private string BucketHost
    {
        get
        {
            var publicUrl = _existing?.PublicUrl ?? Blank(_publicUrl);
            if (publicUrl is not null && Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri)) return uri.Authority;
            var region = _existing?.Region ?? Blank(_region) ?? "us-east-1";
            // A bucket name with dots is addressed by path: the certificate covers one label only.
            return _bucket!.Contains('.') ? $"s3.{region}.amazonaws.com" : $"{_bucket}.s3.{region}.amazonaws.com";
        }
    }

    protected override async Task OnInitializedAsync() =>
        await RunAsync(async () => _connections = await Api.ListOwnConnectionsAsync(), page: true);

    private void StartNew()
    {
        ResetSecrets();
        _existing = null; _name = _serviceUrl = _region = _publicUrl = _roleArn = _externalId = _bucket = null;
        _provider = ConnectionProvider.AwsS3; _mode = CredentialMode.Keys; _step = 1; _probe = null; _created = null;
    }

    private async Task StartAsync(ConnectionDto c)
    {
        ResetSecrets();
        _existing = c; _connectionName = c.Name; _bucket = null; _probe = null; _created = null; _step = 2;
        await RunAsync(async () => _buckets = await Api.ListOwnConnectionBucketsAsync(c.Name), dialog: true);
    }

    private void StartRotate(ConnectionDto c) { ResetSecrets(); _rotating = c; _dialogError = null; }
    private void CloseRotate() { ResetSecrets(); _rotating = null; }
    private void Close() { ResetSecrets(); _step = 0; _dialogError = null; }

    /// <summary>Keys live in the fields only while they are being sent.</summary>
    private void ResetSecrets() => _accessKey = _secretKey = _adminAccessKey = _adminSecretKey = null;

    private async Task SaveConnectionAsync() => await RunAsync(async () =>
    {
        var keys = _mode == CredentialMode.Keys;
        var saved = await Api.CreateOwnConnectionAsync(new CreateConnectionRequest
        {
            Name = _name ?? "", Provider = _provider, ServiceUrl = Blank(_serviceUrl), Region = Blank(_region),
            ForcePathStyle = _pathStyle && _provider != ConnectionProvider.AwsS3, PublicUrl = Blank(_publicUrl), Mode = _mode,
            AccessKey = keys ? Blank(_accessKey) : null, SecretKey = keys ? _secretKey : null,
            RoleArn = _mode == CredentialMode.AssumeRole ? Blank(_roleArn) : null, ExternalId = _mode == CredentialMode.AssumeRole ? Blank(_externalId) : null,
        });
        ResetSecrets();
        _connectionName = saved.Name;
        _connections = await Api.ListOwnConnectionsAsync();
        _step = 2;
    }, dialog: true);

    private async Task TestAsync() => await RunAsync(async () =>
        _probe = await Api.TestOwnConnectionAsync(_connectionName!, Blank(_bucket)), dialog: true);

    private async Task CreateBucketAsync() => await RunAsync(async () =>
    {
        var tags = (_tags ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2 && p[0].Length > 0).ToDictionary(p => p[0].Trim(), p => p[1].Trim());
        _created = await Api.CreateOwnConnectionBucketAsync(_connectionName!, new CreateConnectionBucketRequest
        {
            Name = _newBucket ?? "",
            Options = new BucketCreateOptions
            {
                Encryption = _encryption, KmsKeyId = Blank(_kmsKey), Versioning = _versioning || _objectLock, ObjectLock = _objectLock,
                ObjectLockDays = _objectLock ? _lockDays : null, Tags = tags.Count == 0 ? null : tags,
                AdminAccessKey = Blank(_adminAccessKey), AdminSecretKey = Blank(_adminSecretKey),
            },
        });
        ResetSecrets();
        _bucket = _created.Name;
        _buckets = await Api.ListOwnConnectionBucketsAsync(_connectionName!);
    }, dialog: true);

    private async Task AttachAsync() => await RunAsync(async () =>
    {
        await Api.AttachOwnConnectionAsync(new AttachRequest { Tier = _tier, Connection = _connectionName, Bucket = _bucket, Prefix = Blank(_prefix) });
        _status = L["\"{0}\" is now used for the {1} tier.", _connectionName!, _tier.ToString()];
        _connections = await Api.ListOwnConnectionsAsync();
        Close();
    }, dialog: true);

    private async Task RotateAsync() => await RunAsync(async () =>
    {
        await Api.RotateOwnConnectionKeysAsync(_rotating!.Name, new RotateKeysRequest { AccessKey = _accessKey ?? "", SecretKey = _secretKey ?? "" });
        _status = L["The keys of \"{0}\" were replaced.", _rotating.Name];
        CloseRotate();
        _connections = await Api.ListOwnConnectionsAsync();
    }, dialog: true);

    private async Task DeleteAsync()
    {
        var target = _deleting;
        if (target is null) return;
        await RunAsync(async () =>
        {
            await Api.DeleteOwnConnectionAsync(target.Name);
            _status = L["The connection \"{0}\" was deleted.", target.Name];
            _connections = await Api.ListOwnConnectionsAsync();
        });
        _deleting = null;
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private async Task RunAsync(Func<Task> work, bool page = false, bool dialog = false)
    {
        _busy = true;
        if (dialog) _dialogError = null; else _status = null;
        try
        {
            await work();
        }
        catch (AccessTokenNotAvailableException ex)
        {
            ex.Redirect();
        }
        catch (Exception ex) when (ex is StorageApiException or HttpRequestException)
        {
            var message = ex is StorageApiException { StatusCode: 403 } && page
                ? L["You may not manage storage connections."].Value
                : StorageUi.Describe(ex, L);
            // MinIO's console port answers S3 calls with this; say which address is wanted instead.
            if (message.Contains("API port", StringComparison.OrdinalIgnoreCase))
                message += " " + L["That address is the MinIO web console. Use the S3 API address (port 9000 by default): delete this connection and add it again."];
            if (page) _error = message;
            else if (dialog) _dialogError = message;
            else _status = message;
        }
        finally
        {
            _busy = false;
        }
    }
}
