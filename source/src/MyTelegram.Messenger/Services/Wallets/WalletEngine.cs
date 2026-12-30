using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace MyTelegram.Messenger.Services.Wallets;

public sealed class WalletEngine : ISingletonDependency, IDisposable
{
    private readonly HttpClient _testnet = CreateClient("/run/testgram/engine.sock");
    private readonly HttpClient _mainnet = CreateClient("/run/testgram-mainnet/engine.sock");

    internal static HttpClient CreateClient(string path) => new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                return new NetworkStream(socket, true);
            }
            catch { socket.Dispose(); throw; }
        }
    }) { BaseAddress = new Uri("http://engine/"), Timeout = TimeSpan.FromSeconds(25) };

    public async Task<JsonElement> Call(string operation, object args)
    {
        try
        {
            using var response = await (WalletNetwork.IsMainnet ? _mainnet : _testnet).PostAsJsonAsync(operation, args);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (!response.IsSuccessStatusCode)
                new RpcError((int)response.StatusCode, result.GetProperty("error").GetString()!).ThrowRpcError();
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            new RpcError(500, "WALLET_ENGINE_UNAVAILABLE").ThrowRpcError();
            throw;
        }
    }

    public void Dispose()
    {
        _testnet.Dispose();
        _mainnet.Dispose();
    }
}

internal static class WalletJson
{
    public static string Text(this JsonElement value, string key) => value.GetProperty(key).GetString()!;
    public static long Number(this JsonElement value, string key) =>
        long.Parse(value.GetProperty(key).ToString(), System.Globalization.CultureInfo.InvariantCulture);
    public static string? Optional(this JsonElement value, string key) =>
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
