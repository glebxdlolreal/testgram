using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IGiftIssuer
{
    bool Enabled { get; }
    bool EnabledFor(bool mainnet);
    bool Supports(long giftId);
    string Origin { get; }
    Task<JsonElement> Call(string action, object body);
}

public sealed class GiftIssuer(IConfiguration config, IAppConfigHelper features) : IGiftIssuer, ISingletonDependency, IDisposable
{
    private readonly HttpClient _testnetClient = CreateClient(config["App:GiftIssuer:TestnetSocketPath"] ?? "/run/gift-issuer/issuer.sock");
    private readonly HttpClient _mainnetClient = CreateClient(config["App:GiftIssuer:MainnetSocketPath"] ?? "/run/gift-issuer-mainnet/issuer.sock");

    private static HttpClient CreateClient(string path)
    {
        var client = WalletEngine.CreateClient(path);
        client.Timeout = TimeSpan.FromSeconds(110);
        return client;
    }

    public bool Enabled => EnabledFor(WalletNetwork.IsMainnet);
    public bool EnabledFor(bool mainnet) => config.GetValue<bool>(mainnet
            ? "App:GiftIssuer:MainnetEnabled" : "App:GiftIssuer:Enabled") &&
        features.GetBoolValue("stars_gifts_enabled", false) &&
        features.GetBoolValue(mainnet ? WalletNetwork.Feature : "wallet_available", false);
    public bool Supports(long giftId) => Enabled && giftId > 0;
    public string Origin => config[WalletNetwork.IsMainnet
        ? "App:GiftIssuer:MainnetOrigin" : "App:GiftIssuer:Origin"]!;

    public async Task<JsonElement> Call(string action, object body)
    {
        if (!Enabled) StarGiftErrors.Throw("STARGIFT_EXPORT_UNAVAILABLE");
        try
        {
            using var response = await (WalletNetwork.IsMainnet ? _mainnetClient : _testnetClient).PostAsJsonAsync(action, body);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            new RpcError(503, "GIFT_ISSUER_UNAVAILABLE").ThrowRpcError();
            throw;
        }
    }

    public void Dispose()
    {
        _testnetClient.Dispose();
        _mainnetClient.Dispose();
    }
}
