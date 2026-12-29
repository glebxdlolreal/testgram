using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Services.Wallets;

// Integration boundary for an operator's custodial ledger. The provider must
// map Testgram user IDs itself; an on-chain WalletTg balance is unrelated.
public sealed class WaltLedger(IOptions<MyTelegramMessengerServerOptions> options) : ITransientDependency
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 8192 };
    private sealed record Balance(long UserId, bool? HasBalance, string? Url);

    public async Task<IExistingBalance> Get(long userId)
    {
        var cfg = options.Value;
        if (userId > 0 && Uri.TryCreate(cfg.WaltBalanceEndpoint, UriKind.Absolute, out var endpoint) &&
            endpoint.Scheme == Uri.UriSchemeHttps && endpoint.UserInfo.Length == 0 && !string.IsNullOrWhiteSpace(cfg.WaltBalanceToken))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(new { userId }) };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.WaltBalanceToken);
                using var response = await Http.SendAsync(req);
                if (response.IsSuccessStatusCode &&
                    await response.Content.ReadFromJsonAsync<Balance>() is { HasBalance: bool hasBalance } result &&
                    result.UserId == userId && result.Url is { Length: <= 2048 } &&
                    Uri.TryCreate(result.Url, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps &&
                    link.UserInfo.Length == 0 && (link.Authority == endpoint.Authority || link.Host == "t.me"))
                    return new TExistingBalance { HasBalance = hasBalance, Url = link.AbsoluteUri };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException)
            {
                // Never expose the authenticated request or response in a Telegram error.
            }
        }
        new RpcError(400, "WALT_UNAVAILABLE").ThrowRpcError();
        throw new UnreachableException();
    }
}
