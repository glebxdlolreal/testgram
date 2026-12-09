using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Obtain a list of suggested <a href="https://corefork.telegram.org/api/bots/webapps">mini apps</a> with available <a href="https://corefork.telegram.org/api/bots/referrals">affiliate programs</a>.
/// <code>order_by_revenue</code> and <code>order_by_date</code> are mutually exclusive: if neither is set, results are sorted by profitability.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getSuggestedStarRefBots"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSuggestedStarRefBotsHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetSuggestedStarRefBots, MyTelegram.Schema.Payments.ISuggestedStarRefBots>
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 100;

    protected override async Task<MyTelegram.Schema.Payments.ISuggestedStarRefBots> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Payments.RequestGetSuggestedStarRefBots obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var programsCol = mongoDatabase.GetCollection<BsonDocument>("star_ref_programs");
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var filter = Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Not(Builders<BsonDocument>.Filter.Exists("end_date")),
            Builders<BsonDocument>.Filter.Eq("end_date", BsonNull.Value),
            Builders<BsonDocument>.Filter.Gt("end_date", now)
        );

        var skip = int.TryParse(obj.Offset, out var parsedOffset) && parsedOffset > 0 ? parsedOffset : 0;
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, MaxLimit) : DefaultLimit;

        var totalCount = (int)await programsCol.CountDocumentsAsync(filter);
        if (totalCount == 0)
        {
            return new MyTelegram.Schema.Payments.TSuggestedStarRefBots
            {
                Count = 0,
                SuggestedBots = new TVector<IStarRefProgram>(),
                Users = new TVector<IUser>()
            };
        }

        List<BsonDocument> pagePrograms;
        Dictionary<long, (long WholeStars, int Nanos)> dailyRevenueMap;

        if (obj.OrderByDate)
        {
            pagePrograms = await programsCol.Find(filter)
                .Sort(Builders<BsonDocument>.Sort.Descending("date"))
                .Skip(skip)
                .Limit(limit)
                .ToListAsync();

            var pageBotIds = pagePrograms.Select(p => StarRefAffiliateHelper.ReadInt64(p, "bot_id")).Distinct().ToList();
            var programByBot = pagePrograms.ToDictionary(p => StarRefAffiliateHelper.ReadInt64(p, "bot_id"));
            dailyRevenueMap = await StarRefAffiliateHelper.ComputeDailyRevenuePerUserAsync(mongoDatabase, pageBotIds, programByBot);
        }
        else
        {
            // Profitability / revenue sort depends on computed daily revenue per user and commission_permille.
            var allPrograms = await programsCol.Find(filter).ToListAsync();
            var allBotIds = allPrograms.Select(p => StarRefAffiliateHelper.ReadInt64(p, "bot_id")).Distinct().ToList();
            var programByBot = allPrograms.ToDictionary(p => StarRefAffiliateHelper.ReadInt64(p, "bot_id"));
            dailyRevenueMap = await StarRefAffiliateHelper.ComputeDailyRevenuePerUserAsync(mongoDatabase, allBotIds, programByBot);

            IEnumerable<BsonDocument> ordered = obj.OrderByRevenue
                ? allPrograms
                    .OrderByDescending(p =>
                    {
                        var botId = StarRefAffiliateHelper.ReadInt64(p, "bot_id");
                        var (whole, nanos) = dailyRevenueMap.GetValueOrDefault(botId);
                        var rev = whole + nanos / (double)ChannelRevenueHelper.NanoStarsPerStar;
                        return rev * StarRefAffiliateHelper.ReadInt64(p, "commission_permille");
                    })
                    .ThenByDescending(p => StarRefAffiliateHelper.ReadInt64(p, "commission_permille"))
                    .ThenByDescending(p => StarRefAffiliateHelper.ReadInt64(p, "date"))
                : allPrograms
                    .OrderByDescending(p => StarRefAffiliateHelper.ReadInt64(p, "commission_permille"))
                    .ThenByDescending(p =>
                    {
                        var botId = StarRefAffiliateHelper.ReadInt64(p, "bot_id");
                        return dailyRevenueMap.GetValueOrDefault(botId).WholeStars;
                    })
                    .ThenByDescending(p => StarRefAffiliateHelper.ReadInt64(p, "date"));

            pagePrograms = ordered.Skip(skip).Take(limit).ToList();
        }

        if (pagePrograms.Count == 0)
        {
            return new MyTelegram.Schema.Payments.TSuggestedStarRefBots
            {
                Count = totalCount,
                SuggestedBots = new TVector<IStarRefProgram>(),
                Users = new TVector<IUser>()
            };
        }

        var botIds = pagePrograms.Select(p => StarRefAffiliateHelper.ReadInt64(p, "bot_id")).Distinct().ToList();
        var users = await queryProcessor.ProcessAsync(new GetUsersByUserIdListQuery(botIds));

        var suggestedBots = new TVector<IStarRefProgram>();
        foreach (var program in pagePrograms)
        {
            var botId = StarRefAffiliateHelper.ReadInt64(program, "bot_id");
            var commissionPermille = (int)StarRefAffiliateHelper.ReadInt64(program, "commission_permille");
            var durationMonths = (int)StarRefAffiliateHelper.ReadInt64(program, "duration_months");
            var endDate = (int)StarRefAffiliateHelper.ReadInt64(program, "end_date");
            var (wholeStars, nanos) = dailyRevenueMap.GetValueOrDefault(botId);

            suggestedBots.Add(new TStarRefProgram
            {
                BotId = botId,
                CommissionPermille = commissionPermille,
                DurationMonths = durationMonths > 0 ? durationMonths : null,
                EndDate = endDate > now ? endDate : null,
                DailyRevenuePerUser = new TStarsAmount
                {
                    Amount = wholeStars,
                    Nanos = nanos
                }
            });
        }

        var userList = new TVector<IUser>();
        if (users != null)
        {
            foreach (var user in users)
            {
                userList.Add(StarRefBotUserHelper.BuildBotUser(userConverterService, input, user));
            }
        }

        var nextOffset = skip + pagePrograms.Count < totalCount
            ? (skip + pagePrograms.Count).ToString()
            : null;

        return new MyTelegram.Schema.Payments.TSuggestedStarRefBots
        {
            Count = totalCount,
            SuggestedBots = suggestedBots,
            Users = userList,
            NextOffset = nextOffset
        };
    }
}
