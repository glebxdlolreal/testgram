using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Get <a href="https://corefork.telegram.org/api/stars">Telegram Star</a> or
/// <a href="https://corefork.telegram.org/api/revenue">channel/bot ad revenue statistics »</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsRevenueStats"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetStarsRevenueStatsHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IGraphBuilder graphBuilder,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IMetricsStore? metricsStore = null,
    IAccessHashHelper2? accessHashHelper = null,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsRevenueStats, MyTelegram.Schema.Payments.IStarsRevenueStats>
{
    protected override async Task<MyTelegram.Schema.Payments.IStarsRevenueStats> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsRevenueStats obj)
    {
        if (accessHashHelper != null && obj.Peer is not (null or TInputPeerEmpty or TInputPeerSelf))
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        }

        var currency = obj.Ton ? ChannelRevenueHelper.TonCurrency : ChannelRevenueHelper.StarsCurrency;
        var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var usdRate = obj.Ton ? options.CurrentValue.Rates.TonUsdRate : options.CurrentValue.Rates.StarsUsdRate;
        var withdrawalEnabled = ChannelRevenueHelper.IsWithdrawalEnabled(options.CurrentValue.Stars) &&
                                (appConfigHelper?.GetBoolValue("channel_revenue_withdrawal_enabled", true) ?? true);

        // Own wallet (the Stars/TON balance screen opens stats for the caller's own id), an owned bot,
        // or a channel the caller administers; anything else is PEER_ID_INVALID / CHANNEL_INVALID / CHAT_ADMIN_REQUIRED.
        var wallet = await StarsLedgerQuery.ResolveWalletAsync(
            input,
            obj.Peer,
            obj.Ton,
            peerHelper,
            queryProcessor,
            mongoDatabase,
            rejectMegagroupForTon: true,
            useChannelInvalidError: true);

        long current;
        int currentNanos = 0;
        long overall;
        int overallNanos = 0;
        IStatsGraph graph;
        IStatsGraph? topHoursGraph = null;

        if (wallet.Kind == StarsWalletKind.Channel)
        {
            (current, currentNanos, overall, overallNanos) =
                await ChannelRevenueHelper.GetBalanceWithNanosAsync(mongoDatabase, wallet.PeerId, currency);
            graph = await BuildChannelRevenueGraphAsync(wallet.PeerId, currency, obj.Ton, obj.Dark, nowUnix);
            if (obj.Ton)
            {
                topHoursGraph = await BuildAdImpressionsTopHoursGraphAsync(
                    StatsEntityType.Channel, wallet.PeerId, obj.Dark, nowUnix);
            }
        }
        else if (obj.Ton)
        {
            current = await TonBalanceHelper.GetBalanceAsync(mongoDatabase, wallet.PeerId);
            overall = await TonBalanceHelper.GetOverallRevenueAsync(mongoDatabase, wallet.PeerId, current);
            graph = await BuildUserTonRevenueGraphAsync(wallet.PeerId, obj.Dark, nowUnix);
            if (wallet.Kind == StarsWalletKind.Bot)
            {
                topHoursGraph = await BuildAdImpressionsTopHoursGraphAsync(
                    StatsEntityType.Bot, wallet.PeerId, obj.Dark, nowUnix);
            }
        }
        else
        {
            var balance = await StarsBalanceHelper.GetAmountAsync(mongoDatabase, wallet.PeerId);
            var revenue = await StarsBalanceHelper.GetRevenueAmountAsync(mongoDatabase, wallet.PeerId);
            (current, currentNanos) = (balance.Amount, balance.Nanos);
            (overall, overallNanos) = (revenue.Amount, revenue.Nanos);
            graph = await BuildUserStarsRevenueGraphAsync(wallet.PeerId, obj.Dark, nowUnix);
        }

        return new TStarsRevenueStats
        {
            TopHoursGraph = topHoursGraph,
            Status = new TStarsRevenueStatus
            {
                CurrentBalance = ChannelRevenueHelper.BuildAmount(currency, current, currentNanos),
                AvailableBalance = ChannelRevenueHelper.BuildAmount(currency, current, currentNanos),
                OverallRevenue = ChannelRevenueHelper.BuildAmount(currency, overall, overallNanos),
                WithdrawalEnabled = withdrawalEnabled,
            },
            RevenueGraph = graph,
            UsdRate = usdRate,
        };
    }

    private async Task<IStatsGraph> BuildAdImpressionsTopHoursGraphAsync(
        StatsEntityType entityType,
        long peerId,
        bool dark,
        int nowUnix)
    {
        var totalsByHour = new Dictionary<int, long>();
        if (metricsStore != null)
        {
            var minDay = RevenueGraphHelper.WindowStartDay(nowUnix);
            var maxDay = nowUnix - nowUnix % 86_400;
            var breakdown = await metricsStore.GetBreakdownTotalsAsync(
                new StatsEntityKey(entityType, peerId, 0),
                StatsMetricNames.AdImpressionsByHour,
                minDay,
                maxDay);

            foreach (var (hourKey, count) in breakdown)
            {
                if (int.TryParse(hourKey, out var hour) && hour is >= 0 and <= 23)
                {
                    totalsByHour[hour] = totalsByHour.GetValueOrDefault(hour) + count;
                }
            }
        }

        var spec = RevenueGraphHelper.BuildAdImpressionsTopHoursSpec(totalsByHour);
        return await graphBuilder.BuildInlineAsync(spec, dark, $"ad-impressions:{entityType}:{peerId}", nowUnix);
    }

    private async Task<IStatsGraph> BuildUserStarsRevenueGraphAsync(long userId, bool dark, int nowUnix)
    {
        var since = RevenueGraphHelper.WindowStartDay(nowUnix);
        var filter = Builders<BsonDocument>.Filter.Eq("UserId", userId) &
                     Builders<BsonDocument>.Filter.Gt("Amount", 0L) &
                     Builders<BsonDocument>.Filter.Ne("Refund", true) &
                     Builders<BsonDocument>.Filter.Gte("Date", since);
        var docs = await mongoDatabase.GetCollection<BsonDocument>("star-transactions")
            .Find(filter)
            .ToListAsync();

        var totals = AggregateDailyTotals(docs);
        var spec = RevenueGraphHelper.BuildDailyRevenueSpec(totals, nowUnix, isTon: false);
        return await graphBuilder.BuildInlineAsync(spec, dark, $"stars-revenue:{userId}:{ChannelRevenueHelper.StarsCurrency}", nowUnix);
    }

    private async Task<IStatsGraph> BuildUserTonRevenueGraphAsync(long userId, bool dark, int nowUnix)
    {
        var since = RevenueGraphHelper.WindowStartDay(nowUnix);
        var filter = Builders<BsonDocument>.Filter.Eq("UserId", userId) &
                     Builders<BsonDocument>.Filter.Gt("Amount", 0L) &
                     Builders<BsonDocument>.Filter.Ne("Refund", true) &
                     Builders<BsonDocument>.Filter.Gte("Date", since);
        var docs = await mongoDatabase.GetCollection<BsonDocument>(TonBalanceHelper.TransactionCollection)
            .Find(filter)
            .ToListAsync();

        var totals = AggregateDailyTotals(docs);
        var spec = RevenueGraphHelper.BuildDailyRevenueSpec(totals, nowUnix, isTon: true);
        return await graphBuilder.BuildInlineAsync(spec, dark, $"stars-revenue:{userId}:{ChannelRevenueHelper.TonCurrency}", nowUnix);
    }

    private async Task<IStatsGraph> BuildChannelRevenueGraphAsync(long peerId, string currency, bool isTon, bool dark, int nowUnix)
    {
        var since = RevenueGraphHelper.WindowStartDay(nowUnix);
        var filter = Builders<ChannelRevenueTransactionDocument>.Filter.Eq(x => x.PeerId, peerId)
                     & Builders<ChannelRevenueTransactionDocument>.Filter.Eq(x => x.Currency, currency)
                     & Builders<ChannelRevenueTransactionDocument>.Filter.Gte(x => x.Date, since)
                     & Builders<ChannelRevenueTransactionDocument>.Filter.Gt(x => x.Amount, 0L)
                     & Builders<ChannelRevenueTransactionDocument>.Filter.Ne(x => x.Refund, true);
        var docs = await mongoDatabase.GetCollection<ChannelRevenueTransactionDocument>(ChannelRevenueHelper.TransactionCollection)
            .Find(filter)
            .ToListAsync();

        var totals = new Dictionary<long, long>();
        foreach (var doc in docs)
        {
            var day = (long)doc.Date - doc.Date % 86400;
            totals[day] = totals.GetValueOrDefault(day) + doc.Amount;
        }

        var spec = RevenueGraphHelper.BuildDailyRevenueSpec(totals, nowUnix, isTon: isTon);
        return await graphBuilder.BuildInlineAsync(spec, dark, $"stars-revenue:{peerId}:{currency}", nowUnix);
    }

    private static Dictionary<long, long> AggregateDailyTotals(List<BsonDocument> docs)
    {
        var totals = new Dictionary<long, long>();
        foreach (var doc in docs)
        {
            var timestamp = StarsBalanceHelper.ReadBsonLong(doc, "Date");
            if (timestamp <= 0)
            {
                continue;
            }

            var day = timestamp - timestamp % 86400;
            var amount = StarsBalanceHelper.ReadBsonLong(doc, "Amount");
            if (amount > 0)
            {
                totals[day] = totals.GetValueOrDefault(day) + amount;
            }
        }

        return totals;
    }
}
