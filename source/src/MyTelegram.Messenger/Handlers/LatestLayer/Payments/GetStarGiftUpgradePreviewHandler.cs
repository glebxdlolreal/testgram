using Microsoft.Extensions.Options;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Sample collectible attributes and the (flat or configurable stepped) upgrade price schedule of a gift type.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGiftUpgradePreview"/> </c></para>
/// </summary>
internal sealed class GetStarGiftUpgradePreviewHandler(
    IMongoDatabase mongoDatabase,
    IOptions<StarGiftUpgradeOptions>? upgradeOptions = null)
    : RpcResultObjectHandler<RequestGetStarGiftUpgradePreview, IStarGiftUpgradePreview>
{
    protected override async Task<IStarGiftUpgradePreview> HandleCoreAsync(
        IRequestInput input,
        RequestGetStarGiftUpgradePreview obj)
    {
        var gift = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
            .Find(d => d.GiftId == obj.GiftId)
            .FirstOrDefaultAsync();
        if (gift?.UpgradeStars is not > 0)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
            return null!;
        }

        var now = CurrentDate;
        var basePrice = gift.UpgradeStars.Value;
        var opts = upgradeOptions?.Value;

        var prices = BuildPricesSchedule(gift, opts, now, basePrice);
        var nextPrices = BuildNextPricesSchedule(gift, opts, prices, now);

        return new TStarGiftUpgradePreview
        {
            SampleAttributes = await UpgradeAttributeHelper.GetSampleAsync(mongoDatabase, gift),
            Prices = new TVector<IStarGiftUpgradePrice>(prices),
            NextPrices = new TVector<IStarGiftUpgradePrice>(nextPrices),
        };
    }

    private static List<IStarGiftUpgradePrice> BuildPricesSchedule(
        StarGiftDocument gift,
        StarGiftUpgradeOptions? opts,
        int now,
        long basePrice)
    {
        if (gift.UpgradePrices is { Count: > 0 })
        {
            return gift.UpgradePrices
                .Where(s => s.UpgradeStars > 0)
                .OrderBy(s => s.Date)
                .Select(s => (IStarGiftUpgradePrice)new TStarGiftUpgradePrice
                {
                    Date = s.Date > 0 ? s.Date : now,
                    UpgradeStars = s.UpgradeStars
                })
                .ToList();
        }

        if (opts?.PerGiftPrices != null &&
            opts.PerGiftPrices.TryGetValue(gift.GiftId, out var giftSteps) &&
            giftSteps is { Count: > 0 })
        {
            var mapped = MapConfigSteps(giftSteps, now, basePrice);
            if (mapped.Count > 0)
            {
                return mapped;
            }
        }

        if (opts?.DefaultSteps is { Count: > 0 })
        {
            var mapped = MapConfigSteps(opts.DefaultSteps, now, basePrice);
            if (mapped.Count > 0)
            {
                return mapped;
            }
        }

        return [new TStarGiftUpgradePrice { Date = now, UpgradeStars = basePrice }];
    }

    private static List<IStarGiftUpgradePrice> BuildNextPricesSchedule(
        StarGiftDocument gift,
        StarGiftUpgradeOptions? opts,
        List<IStarGiftUpgradePrice> prices,
        int now)
    {
        var basePrice = gift.UpgradeStars!.Value;

        if (gift.NextUpgradePrices is { Count: > 0 })
        {
            var explicitNext = gift.NextUpgradePrices
                .Where(s => s.UpgradeStars > 0)
                .OrderBy(s => s.Date)
                .Select(s => (IStarGiftUpgradePrice)new TStarGiftUpgradePrice
                {
                    Date = s.Date > 0 ? s.Date : now,
                    UpgradeStars = s.UpgradeStars
                })
                .ToList();
            if (explicitNext.Count > 0)
            {
                return explicitNext;
            }
        }

        if (opts?.PerGiftNextPrices != null &&
            opts.PerGiftNextPrices.TryGetValue(gift.GiftId, out var configNext) &&
            configNext is { Count: > 0 })
        {
            var mapped = MapConfigSteps(configNext, now, basePrice);
            if (mapped.Count > 0)
            {
                return mapped;
            }
        }

        var upcoming = prices
            .Where(p => p.Date > now)
            .OrderBy(p => p.Date)
            .ToList();

        return upcoming.Count > 0 ? upcoming : [prices[^1]];
    }

    private static List<IStarGiftUpgradePrice> MapConfigSteps(
        List<StarGiftUpgradeStepConfig> steps,
        int now,
        long basePrice)
    {
        var result = new List<IStarGiftUpgradePrice>(steps.Count);
        foreach (var step in steps)
        {
            var stars = step.UpgradeStars > 0
                ? step.UpgradeStars
                : Math.Max(1L, (long)Math.Round(basePrice * (step.PriceMultiplier > 0 ? step.PriceMultiplier : 1.0)));
            var date = step.Date > 0 ? step.Date : now + step.OffsetSeconds;
            result.Add(new TStarGiftUpgradePrice { Date = date, UpgradeStars = stars });
        }

        return result.OrderBy(p => p.Date).ToList();
    }
}
