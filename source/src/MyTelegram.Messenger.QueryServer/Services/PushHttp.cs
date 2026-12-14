using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using MyTelegram.Messenger.Services.WebFiles;

namespace MyTelegram.Messenger.QueryServer.Services;

internal static class PushHttp
{
    private static readonly Meter Meter = new("MyTelegram.Push");
    internal static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("push.outcomes");
    internal static readonly Counter<long> Skips = Meter.CreateCounter<long>("push.skips");
    internal static readonly Counter<long> Overflows = Meter.CreateCounter<long>("push.queue.overflows");
    private static readonly Counter<long> Retries = Meter.CreateCounter<long>("push.retries");
    private static long _version;

    // These destinations are supplied by clients. Validate the actual address used to connect.
    internal static readonly HttpClient SubscriptionClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = async (context, ct) =>
        {
            var endpoint = context.DnsEndPoint;
            if (context.InitialRequestMessage.RequestUri?.Scheme != Uri.UriSchemeHttps)
                throw new HttpRequestException("HTTPS required");
            var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct);
            if (addresses.Length == 0 || addresses.Any(WebFileMediaResolver.IsPrivateOrReservedIp))
                throw new HttpRequestException("Invalid subscription destination");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(addresses, endpoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    });

    internal static async Task<PushSendOutcome> PutVersionAsync(HttpClient http, string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
            return PushSendOutcome.PermanentFailure;
        long previous, next;
        do
        {
            previous = Interlocked.Read(ref _version);
            next = Math.Max(previous + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        } while (Interlocked.CompareExchange(ref _version, next, previous) != previous);
        using var request = new HttpRequestMessage(HttpMethod.Put, uri)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["version"] = next.ToString(CultureInfo.InvariantCulture) })
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await SendAsync(http, request, timeout.Token);
        return response.IsSuccessStatusCode ? PushSendOutcome.Delivered :
            response.StatusCode == HttpStatusCode.Gone ? PushSendOutcome.TokenInvalidated : Failure(response);
    }

    internal static PushSendOutcome Failure(HttpResponseMessage response) =>
        (int)response.StatusCode is 408 or 429 or >= 500 ? PushSendOutcome.TransientFailure : PushSendOutcome.PermanentFailure;

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(100 << attempt);
            using var copy = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version, VersionPolicy = request.VersionPolicy
            };
            foreach (var header in request.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (body != null)
            {
                copy.Content = new ByteArrayContent(body);
                foreach (var header in request.Content!.Headers) copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            try
            {
                var response = await client.SendAsync(copy, ct);
                if (attempt == 2 || response.IsSuccessStatusCode || Failure(response) != PushSendOutcome.TransientFailure)
                    return response;
                var retry = response.Headers.RetryAfter;
                var requested = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                if (requested > TimeSpan.FromSeconds(3)) return response;
                if (requested > delay) delay = requested.Value;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < 2 && !ct.IsCancellationRequested) { }
            Retries.Add(1);
            await Task.Delay(delay, ct);
        }
    }
}
