using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;

/// <summary>
/// Reads the bytes behind a ticket's link with the SSRF guard on (see <see cref="TicketUrlRules"/>): the link must point at a
/// configured storage endpoint (the host's connections, the tenant's own, <c>Storage:Exchange:AllowedHosts</c>); redirects are not followed
/// (a redirect is how an allowed host would point the module elsewhere); a host matched only by a wildcard is connected to
/// only at public addresses, checked at connect time, so a name that resolves differently the second time is no way round;
/// the answer must be 200 with the length the ticket promised.
/// </summary>
internal sealed class TicketFetcher(IOptions<BlobConnectionsOptions> connections, IOptions<StorageOptions> options, ITenantConnectionSource tenant) : ITicketFetcher
{
    private static readonly HttpRequestOptionsKey<bool> TrustedKey = new("storage.ticket-trusted");
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = ConnectAsync
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<string?> CheckAsync(Uri url, CancellationToken ct) => (await DecideAsync(url, ct)).Problem;

    public async Task<BlobContent> OpenAsync(Uri url, long expectedSize, CancellationToken ct)
    {
        var decision = await DecideAsync(url, ct);
        if (decision.Problem is { } problem) throw new TicketLinkException(problem);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(TrustedKey, decision.Trusted);
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(TimeSpan.FromSeconds(60));
        HttpResponseMessage response;
        try { response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new HttpRequestException("The link did not answer in time."); }
        catch (HttpRequestException e) when (e.InnerException is TicketLinkException refused) { throw refused; }
        try
        {
            if ((int)response.StatusCode is >= 300 and < 400) throw new TicketLinkException("The link redirects; redirects are not followed.");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                throw new TicketLinkException($"The link no longer works ({(int)response.StatusCode}); it has probably expired.");
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length != expectedSize) throw new TicketLinkException($"The link's answer is {(length?.ToString() ?? "of unknown length")} bytes, the ticket says {expectedSize}.");
            var stream = await response.Content.ReadAsStreamAsync(ct);
            return new BlobContent(new OwningStream(stream, response), expectedSize);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<TicketUrlDecision> DecideAsync(Uri url, CancellationToken ct) =>
        TicketUrlRules.Decide(url, await AllowedAsync(ct));

    /// <summary>The endpoints of every connection the tenant can use (the host's and its own), and the configured extra hosts.</summary>
    private async Task<List<string>> AllowedAsync(CancellationToken ct)
    {
        var allowed = new List<string>(options.Value.Exchange.AllowedHosts);
        foreach (var c in connections.Value.Connections.Values)
            if (c.Kind == BlobConnectionKind.S3) Add(allowed, c);
        foreach (var own in await tenant.AllAsync(ct))
            if (own.Options is { } o) Add(allowed, o);
        return allowed;
    }

    private static void Add(List<string> allowed, BlobConnectionOptions c)
    {
        if (TicketUrlRules.EntryOf(c.ServiceUrl, awsWhenEmpty: true) is { } service) allowed.Add(service);
        if (!string.IsNullOrWhiteSpace(c.PublicUrl) && TicketUrlRules.EntryOf(c.PublicUrl, awsWhenEmpty: false) is { } publicUrl) allowed.Add(publicUrl);
    }

    /// <summary>Connects to the host's addresses; an untrusted host (wildcard match) only to public ones.</summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var trusted = context.InitialRequestMessage?.Options.TryGetValue(TrustedKey, out var t) == true && t;
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        if (!trusted) addresses = [.. addresses.Where(TicketUrlRules.IsPublicAddress)];
        if (addresses.Length == 0) throw new TicketLinkException($"'{context.DnsEndPoint.Host}' does not resolve to a public address.");
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                socket.Dispose();
                last = e;
            }
        }
        throw new HttpRequestException($"Could not connect to '{context.DnsEndPoint.Host}'.", last);
    }

    /// <summary>The response's stream, disposing the response with it.</summary>
    private sealed class OwningStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
