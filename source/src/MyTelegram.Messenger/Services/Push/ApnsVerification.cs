using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Push;

// Apple push possession challenge (not App Attest). The retry is valid only for
// this session and the original TL payload, including its SRP proof.
public sealed class ApnsVerification(IOptions<MyTelegramMessengerServerOptions> options,
    IQueryProcessor queries, IConnectionMultiplexer redis) : ITransientDependency
{
    private static readonly AsyncLocal<IObject?> Verified = new();
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(8) };

    private static string Key(IRequestInput input, IObject query, string nonce) =>
        $"apns:verify:{input.UserId}:{input.PermAuthKeyId}:{nonce}:{Convert.ToHexString(SHA256.HashData(query.ToBytes()!))}";

    public async Task<IObject> ExecuteAsync(IRequestInput input, RequestInvokeWithApnsSecret obj, Func<Task<IObject>> run)
    {
        if (input.UserId <= 0 || input.PermAuthKeyId == 0 || input.DeviceType != DeviceType.Ios ||
            obj.Nonce.Length != 32 || !obj.Nonce.All(Uri.IsHexDigit) || obj.Secret.Length != 64)
            new RpcError(403, "APNS_SECRET_INVALID").ThrowRpcError();
        var expected = (byte[]?)await redis.GetDatabase().StringGetDeleteAsync(Key(input, obj.Query, obj.Nonce));
        if (expected == null || !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(obj.Secret))))
            new RpcError(403, "APNS_SECRET_INVALID").ThrowRpcError();
        var previous = Verified.Value;
        Verified.Value = obj.Query;
        try { return await run(); }
        finally { Verified.Value = previous; }
    }

    public async Task RequireAsync(IRequestInput input, IObject query)
    {
        var cfg = options.Value.Push.Apns;
        if (input.DeviceType != DeviceType.Ios || !cfg.VerifyWalletOperations || ReferenceEquals(Verified.Value, query)) return;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.BundleId) || input.UserId <= 0 || input.PermAuthKeyId == 0)
            new RpcError(403, "APNS_VERIFY_UNAVAILABLE").ThrowRpcError();
        var devices = await queries.ProcessAsync(new GetPushDevicesQuery(input.UserId));
        var device = devices.FirstOrDefault(d => d.UserId == input.UserId && d.PermAuthKeyId == input.PermAuthKeyId &&
            d.TokenType == 1 && d.Token.Length is > 0 and <= 512 && d.Token.All(Uri.IsHexDigit));
        if (device == null) new RpcError(403, "APNS_VERIFY_UNAVAILABLE").ThrowRpcError();
        var db = redis.GetDatabase();
        if (!await db.StringSetAsync($"apns:wait:{input.UserId}:{input.PermAuthKeyId}", 1, TimeSpan.FromSeconds(15), when: When.NotExists))
            new RpcError(420, "FLOOD_WAIT_15").ThrowRpcError();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var host = device!.AppSandbox ? "api.development.push.apple.com" : "api.push.apple.com";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/3/device/{device.Token}")
            {
                Version = new Version(2, 0), VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = JsonContent.Create(new { aps = new Dictionary<string, int> { ["content-available"] = 1 },
                    verify_nonce = nonce, verify_secret = secret })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("bearer", await ApnsProvider.GetProviderJwtAsync(cfg));
            request.Headers.Add("apns-topic", cfg.BundleId);
            request.Headers.Add("apns-push-type", "background");
            request.Headers.Add("apns-priority", "5");
            request.Headers.Add("apns-expiration", "0");
            using var result = await Http.SendAsync(request);
            result.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or CryptographicException or FormatException or ArgumentException)
        {
            new RpcError(403, "APNS_VERIFY_UNAVAILABLE").ThrowRpcError();
        }
        await db.StringSetAsync(Key(input, query, nonce), SHA256.HashData(Encoding.UTF8.GetBytes(secret)), TimeSpan.FromSeconds(30));
        new RpcError(403, $"APNS_VERIFY_CHECK_{nonce}").ThrowRpcError();
    }
}
