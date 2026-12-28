using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MyTelegram.Messenger.Services.Auth;

internal interface IFirebasePnvProvider
{
    Task<string> GetPayloadAsync(string nonce);
    Task<string> VerifyAsync(string nonce, string googleToken);
}

// Android sends the raw vp_token.firebase credential, not a phone number or an ID token.
// Exchange through the configured Firebase SDK bridge, then verify Google's proof locally.
internal sealed class FirebasePnvProvider(IOptions<MyTelegramMessengerServerOptions> options, IJwksProvider keys)
    : IFirebasePnvProvider, ITransientDependency
{
    private const string Jwks = "https://fpnv.googleapis.com/v1beta/jwks";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 65536
    };

    private async Task<string> RequestAsync(string action, object data, string property)
    {
        var cfg = options.Value.FirebasePnv;
        if (!Uri.TryCreate(cfg.ProviderUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !long.TryParse(cfg.ProjectNumber, out var project) || project <= 0 || string.IsNullOrWhiteSpace(cfg.ProviderToken))
            new RpcError(400, "FIREBASE_PNV_UNAVAILABLE").ThrowRpcError();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, cfg.ProviderUrl.TrimEnd('/') + "/" + action);
            request.Headers.Authorization = new("Bearer", cfg.ProviderToken);
            request.Content = JsonContent.Create(data);
            using var response = await Client.SendAsync(request);
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                RpcErrors.RpcErrors400.CredentialInvalid.ThrowRpcError();
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty(property, out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
            {
                if (action == "exchange") return text;
                using var payload = JsonDocument.Parse(text);
                if (payload.RootElement.ValueKind == JsonValueKind.Object &&
                    payload.RootElement.TryGetProperty("id", out var id) && id.ValueEquals("firebase"))
                    return text;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Never put the raw credential, provider response or request headers into RPC errors.
        }
        new RpcError(500, "FIREBASE_PNV_UNAVAILABLE").ThrowRpcError();
        return null!;
    }

    public Task<string> GetPayloadAsync(string nonce) =>
        RequestAsync("intent", new { nonce }, "digital_credential_payload");

    public async Task<string> VerifyAsync(string nonce, string googleToken)
    {
        var token = await RequestAsync("exchange", new { nonce, google_token = googleToken }, "token");
        try
        {
            var jwks = new JsonWebKeySet(await keys.GetJwksJsonAsync(Jwks));
            return await ValidateAsync(token, nonce, options.Value.FirebasePnv.ProjectNumber, jwks.GetSigningKeys());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ArgumentException)
        {
            new RpcError(500, "FIREBASE_PNV_UNAVAILABLE").ThrowRpcError();
            return null!;
        }
    }

    internal static async Task<string> ValidateAsync(string token, string nonce, string project, IEnumerable<SecurityKey> keys)
    {
        var issuer = "https://fpnv.googleapis.com/projects/" + project;
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = issuer, ValidAudience = issuer, ValidTypes = ["JWT"],
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256], IssuerSigningKeys = keys,
            ValidateIssuerSigningKey = true, RequireSignedTokens = true, ValidateLifetime = true,
            RequireExpirationTime = true, ClockSkew = TimeSpan.Zero
        });
        if (result.IsValid && result.SecurityToken is JsonWebToken jwt &&
            jwt.TryGetPayloadValue<string>("nonce", out var challenge) && challenge == nonce &&
            (!jwt.TryGetPayloadValue<object>("test_number", out var test) || test is false) &&
            jwt.Subject is { Length: >= 6 and <= 16 } phone && phone[0] == '+' && phone[1] != '0' &&
            phone[1..].All(char.IsAsciiDigit))
            return phone[1..];

        RpcErrors.RpcErrors400.CredentialInvalid.ThrowRpcError();
        return null!;
    }
}
