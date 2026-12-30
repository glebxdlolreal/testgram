using System.Net.Http.Json;
using System.Text.Json;
using System.Net.Http;
using Microsoft.Extensions.Caching.Memory;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>See https://corefork.telegram.org/method/payments.getCurrencyRates</summary>
internal sealed class GetCurrencyRatesHandler
    : RpcResultObjectHandler<RequestGetCurrencyRates, ICurrencyRates>
{
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions());
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(8) };

    protected override async Task<ICurrencyRates> HandleCoreAsync(IRequestInput input, RequestGetCurrencyRates obj)
    {
        try
        {
            var rates = await Cache.GetOrCreateAsync("payments:rates:usd", async entry =>
            {
                var json = await Client.GetFromJsonAsync<JsonElement>("https://open.er-api.com/v6/latest/USD");
                var result = json.GetProperty("rates").EnumerateObject()
                    .Where(x => x.Name.Length == 3 && x.Value.TryGetDouble(out var n) && double.IsFinite(n) && n > 0)
                    .ToDictionary(x => x.Name, x => x.Value.GetDouble());
                if (json.GetProperty("base_code").GetString() != "USD" || result.Count < 2 ||
                    result.GetValueOrDefault("USD") != 1) throw new JsonException();
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
                return result;
            });
            return new TCurrencyRates { Rates = new TVector<ICurrencyRate>(rates!.Select(x =>
                new TCurrencyRate { Currency = x.Key, Rate = x.Value })) };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            new RpcError(500, "CURRENCY_RATES_UNAVAILABLE").ThrowRpcError();
            throw;
        }
    }
}
