using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.Services.Payments;

/// <summary>
/// Shared StarRef / Affiliate helpers for referral resolution, commission crediting,
/// and real <c>daily_revenue_per_user</c> calculation from Stars transaction history.
/// </summary>
internal static class StarRefAffiliateHelper
{
    private const int LookbackDays = 30;

    /// <summary>
    /// Extracts the raw <c>link_id</c> from a <c>contacts.resolveUsername</c> <c>referer</c> string,
    /// stripping optional URL/query parameters and the <c>_tgr_</c> Telegram referral prefix.
    /// </summary>
    public static string ExtractLinkId(string referer)
    {
        var linkId = referer.Trim();
        if (linkId.Contains('?'))
        {
            linkId = linkId.Split('?').Last();
        }

        if (linkId.Contains('='))
        {
            linkId = linkId.Split('=').Last();
        }

        if (linkId.StartsWith("_tgr_", StringComparison.OrdinalIgnoreCase))
        {
            linkId = linkId[5..];
        }

        return linkId;
    }

    public static async Task<(long Amount, int Permille, long PeerId, PeerType PeerType)> ResolveAffiliateAsync(
        IMongoDatabase mongoDatabase,
        long userId,
        long botId,
        long totalAmount)
    {
        var referral = await mongoDatabase.GetCollection<BsonDocument>("star_referrals")
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("user_id", userId),
                Builders<BsonDocument>.Filter.Eq("bot_id", botId),
                Builders<BsonDocument>.Filter.Ne("revoked", true)))
            .FirstOrDefaultAsync();

        if (referral == null)
        {
            return (0, 0, 0, PeerType.User);
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expiresAt = ReadInt64(referral, "expires_at");
        if (expiresAt > 0 && expiresAt <= now)
        {
            return (0, 0, 0, PeerType.User);
        }

        var permille = (int)ReadInt64(referral, "commission_permille");
        if (permille <= 0)
        {
            return (0, 0, 0, PeerType.User);
        }

        var amount = totalAmount * permille / 1000;

        // Canonical schema written by Contacts.ResolveUsernameHandler: affiliate_peer_id + affiliate_peer_type.
        var affiliatePeerId = ReadInt64(referral, "affiliate_peer_id");
        if (affiliatePeerId > 0)
        {
            var rawPeerType = (PeerType)(int)ReadInt64(referral, "affiliate_peer_type");
            var normalizedType = rawPeerType == PeerType.Channel ? PeerType.Channel : PeerType.User;
            return (amount, permille, affiliatePeerId, normalizedType);
        }

        // Legacy fallback fields: peer_user_id / peer_channel_id.
        var peerUserId = ReadInt64(referral, "peer_user_id");
        if (peerUserId > 0)
        {
            return (amount, permille, peerUserId, PeerType.User);
        }

        var peerChannelId = ReadInt64(referral, "peer_channel_id");
        if (peerChannelId > 0)
        {
            return (amount, permille, peerChannelId, PeerType.Channel);
        }

        return (0, 0, 0, PeerType.User);
    }

    public static async Task IncrementConnectionRevenueAsync(
        IMongoDatabase mongoDatabase,
        long botId,
        long affiliatePeerId,
        PeerType affiliatePeerType,
        long commissionAmount)
    {
        if (commissionAmount <= 0 || affiliatePeerId <= 0)
        {
            return;
        }

        var connectionsCol = mongoDatabase.GetCollection<BsonDocument>("connected_star_ref_bots");
        var peerFilter = Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("peer_id", affiliatePeerId),
            affiliatePeerType == PeerType.Channel
                ? Builders<BsonDocument>.Filter.Eq("peer_channel_id", affiliatePeerId)
                : Builders<BsonDocument>.Filter.Eq("peer_user_id", affiliatePeerId));

        await connectionsCol.UpdateOneAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("bot_id", botId),
                peerFilter),
            Builders<BsonDocument>.Update.Inc("revenue", commissionAmount));
    }

    /// <summary>
    /// Computes real <c>daily_revenue_per_user</c> (in Stars + nanostars) for each bot from
    /// incoming non-refund Stars transactions over the last 30 days (with fallback to explicit
    /// <c>daily_revenue_per_user</c> on <c>star_ref_programs</c> or affiliate revenue when present,
    /// and 0 when a bot has no recorded revenue — never a hardcoded constant).
    /// </summary>
    public static async Task<Dictionary<long, (long WholeStars, int Nanos)>> ComputeDailyRevenuePerUserAsync(
        IMongoDatabase mongoDatabase,
        IReadOnlyCollection<long> botIds,
        IReadOnlyDictionary<long, BsonDocument>? programDocs = null)
    {
        var results = new Dictionary<long, (long WholeStars, int Nanos)>();
        if (botIds.Count == 0)
        {
            return results;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var since = now - LookbackDays * 86_400;

        var txDocs = await mongoDatabase.GetCollection<BsonDocument>("star-transactions")
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.In("UserId", botIds),
                Builders<BsonDocument>.Filter.Gt("Amount", 0L),
                Builders<BsonDocument>.Filter.Ne("Refund", true),
                Builders<BsonDocument>.Filter.Gte("Date", since)))
            .ToListAsync();

        var groupedByBot = txDocs
            .GroupBy(d => ReadInt64(d, "UserId"))
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var botId in botIds)
        {
            if (groupedByBot.TryGetValue(botId, out var txs) && txs.Count > 0)
            {
                long totalStars = 0;
                var distinctPayers = new HashSet<long>();
                var earliestDate = now;

                foreach (var tx in txs)
                {
                    var amt = ReadInt64(tx, "Amount");
                    if (amt <= 0) continue;

                    totalStars += amt;
                    var payer = ReadInt64(tx, "PeerUserId");
                    if (payer > 0)
                    {
                        distinctPayers.Add(payer);
                    }

                    var txDate = (int)ReadInt64(tx, "Date");
                    if (txDate > 0 && txDate < earliestDate)
                    {
                        earliestDate = txDate;
                    }
                }

                var userCount = Math.Max(1, distinctPayers.Count);
                var elapsedDays = Math.Clamp((double)(now - earliestDate) / 86_400.0, 1.0, LookbackDays);
                var daily = totalStars / (userCount * elapsedDays);
                var whole = (long)Math.Floor(daily);
                var nanos = (int)Math.Round((daily - whole) * ChannelRevenueHelper.NanoStarsPerStar);
                if (nanos >= ChannelRevenueHelper.NanoStarsPerStar)
                {
                    whole++;
                    nanos -= ChannelRevenueHelper.NanoStarsPerStar;
                }

                results[botId] = (whole, Math.Max(0, nanos));
                continue;
            }

            if (programDocs != null &&
                programDocs.TryGetValue(botId, out var prog) &&
                prog.TryGetValue("daily_revenue_per_user", out var storedRev) &&
                !storedRev.IsBsonNull)
            {
                var explicitVal = storedRev.BsonType switch
                {
                    BsonType.Int64 => storedRev.AsInt64,
                    BsonType.Int32 => storedRev.AsInt32,
                    BsonType.Double => (long)storedRev.AsDouble,
                    _ => 0L
                };
                results[botId] = (Math.Max(0L, explicitVal), 0);
                continue;
            }

            results[botId] = (0L, 0);
        }

        return results;
    }

    public static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0L;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0L
        };
    }
}
