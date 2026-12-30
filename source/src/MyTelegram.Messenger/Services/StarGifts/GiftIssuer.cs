using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IGiftIssuer
{
    bool Enabled { get; }
    bool Supports(long giftId);
    string Origin { get; }
    Task<JsonElement> Call(string action, object body);
}

public sealed class GiftIssuer(IConfiguration config, IAppConfigHelper features) : IGiftIssuer, ISingletonDependency, IDisposable
{
    private readonly HttpClient _client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = WalletEngine.CreateClient("/run/gift-issuer/issuer.sock");
        // First withdrawal may need confirmations for both the collection and the item.
        client.Timeout = TimeSpan.FromSeconds(110);
        return client;
    }

    public bool Enabled => config.GetValue<bool>("App:GiftIssuer:Enabled") &&
        features.GetBoolValue("stars_gifts_enabled", false) && features.GetBoolValue("wallet_available", false)
        && !WalletNetwork.IsMainnet;
    public bool Supports(long giftId) => Enabled && giftId > 0;
    public string Origin => config["App:GiftIssuer:Origin"]!;

    public async Task<JsonElement> Call(string action, object body)
    {
        if (!Enabled) StarGiftErrors.Throw("STARGIFT_EXPORT_UNAVAILABLE");
        try
        {
            using var response = await _client.PostAsJsonAsync(action, body);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            new RpcError(503, "GIFT_ISSUER_UNAVAILABLE").ThrowRpcError();
            throw;
        }
    }

    public void Dispose() => _client.Dispose();
}
