using MyTelegram.Schema.Payments;

using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Get <a href="https://corefork.telegram.org/api/stars">Telegram Star revenue statistics »</a>.
/// Possible errors
/// Code Type Description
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
    IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsRevenueStats, MyTelegram.Schema.Payments.IStarsRevenueStats>
{
    protected override async Task<MyTelegram.Schema.Payments.IStarsRevenueStats> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsRevenueStats obj)
    {
        var currency = obj.Ton ? ChannelRevenueHelper.TonCurrency : ChannelRevenueHelper.StarsCurrency;
        var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var usdRate = obj.Ton ? options.CurrentValue.Rates.TonUsdRate : options.CurrentValue.Rates.StarsUsdRate;

        // Own wallet (the Stars balance screen opens the stats for the caller's own id), an owned bot,
        // or a channel the caller administers; anything else is PEER_ID_INVALID / CHAT_ADMIN_REQUIRED.
        var wallet = await StarsLedgerQuery.ResolveWalletAsync(input, obj.Peer, obj.Ton, peerHelper, queryProcessor, mongoDatabase);

        long current;
        int currentNanos = 0;
        long overall;
        int overallNanos = 0;
        IStatsGraph graph;
        if (wallet.Kind == StarsWalletKind.Channel)
        {
            (current, currentNanos, overall, overallNanos) =
                await ChannelRevenueHelper.GetBalanceWithNanosAsync(mongoDatabase, wallet.PeerId, currency);
            graph = await BuildRevenueGraphAsync(wallet.PeerId, currency, obj.Dark, nowUnix);
        }
        else
        {
            current = obj.Ton
                ? await TonBalanceHelper.GetBalanceAsync(mongoDatabase, wallet.PeerId)
                : await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, wallet.PeerId);
            overall = obj.Ton ? current : await GetOverallStarsRevenueAsync(wallet.PeerId);
            graph = obj.Ton
                ? await BuildRevenueGraphAsync(wallet.PeerId, currency, obj.Dark, nowUnix)
                : await BuildBotStarsRevenueGraphAsync(wallet.PeerId, obj.Dark, nowUnix);
        }

        return new TStarsRevenueStats
        {
            Status = new TStarsRevenueStatus
            {
                CurrentBalance = ChannelRevenueHelper.BuildAmount(currency, current, currentNanos),
                AvailableBalance = ChannelRevenueHelper.BuildAmount(currency, current, currentNanos),
                OverallRevenue = ChannelRevenueHelper.BuildAmount(currency, overall, overallNanos),
                // Withdrawals go through Fragment, which this server is not connected to, so
                // payments.getStarsRevenueWithdrawalUrl cannot succeed; advertising it would only
                // show a button that always fails.
                WithdrawalEnabled = ChannelRevenueHelper.WithdrawalEnabled,
            },
            RevenueGraph = graph,
            UsdRate = usdRate,
        };
    }

    private async Task<long> GetOverallStarsRevenueAsync(long botUserId)
    {
        var docs = await mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("star-transactions")
            .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("UserId", botUserId) &
                  Builders<MongoDB.Bson.BsonDocument>.Filter.Gt("Amount", 0L))
            .ToListAsync();

        return docs.Sum(x => x.TryGetValue("Amount", out var amount) && amount.IsInt64 ? amount.AsInt64 : 0L);
    }

    private async Task<IStatsGraph> BuildBotStarsRevenueGraphAsync(long botUserId, bool dark, int nowUnix)
    {
        var since = RevenueGraphHelper.WindowStartDay(nowUnix);
        var docs = await mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("star-transactions")
            .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("UserId", botUserId) &
                  Builders<MongoDB.Bson.BsonDocument>.Filter.Gt("Amount", 0L) &
                  Builders<MongoDB.Bson.BsonDocument>.Filter.Gte("Date", since))
            .ToListAsync();

        var totals = new Dictionary<long, long>();
        foreach (var doc in docs)
        {
            if (!doc.TryGetValue("Date", out var date) || !(date.IsInt32 || date.IsInt64))
            {
                continue;
            }

            var timestamp = date.IsInt64 ? date.AsInt64 : date.AsInt32;
            var day = timestamp - timestamp % 86400;
            var amount = doc.TryGetValue("Amount", out var value) && value.IsInt64 ? value.AsInt64 : 0L;
            totals[day] = totals.GetValueOrDefault(day) + amount;
        }

        var spec = RevenueGraphHelper.BuildDailyRevenueSpec(totals, nowUnix);
        return await graphBuilder.BuildInlineAsync(spec, dark, $"stars-revenue:{botUserId}:{ChannelRevenueHelper.StarsCurrency}", nowUnix);
    }

    private async Task<IStatsGraph> BuildRevenueGraphAsync(long peerId, string currency, bool dark, int nowUnix)
    {
        var since = RevenueGraphHelper.WindowStartDay(nowUnix);
        var filter = Builders<ChannelRevenueTransactionDocument>.Filter.Eq(x => x.PeerId, peerId)
                     & Builders<ChannelRevenueTransactionDocument>.Filter.Eq(x => x.Currency, currency)
                     & Builders<ChannelRevenueTransactionDocument>.Filter.Gte(x => x.Date, since)
                     & Builders<ChannelRevenueTransactionDocument>.Filter.Gt(x => x.Amount, 0L);
        var docs = await mongoDatabase.GetCollection<ChannelRevenueTransactionDocument>(ChannelRevenueHelper.TransactionCollection)
            .Find(filter).ToListAsync();

        var totals = new Dictionary<long, long>();
        foreach (var doc in docs)
        {
            var day = (long)doc.Date - doc.Date % 86400;
            totals[day] = totals.GetValueOrDefault(day) + doc.Amount;
        }

        var spec = RevenueGraphHelper.BuildDailyRevenueSpec(totals, nowUnix);
        return await graphBuilder.BuildInlineAsync(spec, dark, $"stars-revenue:{peerId}:{currency}", nowUnix);
    }
}
