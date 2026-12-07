using MongoDB.Driver;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Pushes <c>updateStarsBalance</c> / <c>updateStarsRevenueStatus</c> to clients in realtime.
/// Mirrors the behaviour of upstream Telegram, where any balance change is followed by a
/// matching update so the client UI refreshes without re-polling <c>payments.getStarsStatus</c>.
/// </summary>
public static class BalancePushHelper
{
    /// <summary>Push the current stars balance of a user to all their sessions.</summary>
    public static async Task PushStarsBalanceAsync(IObjectMessageSender sender, IMongoDatabase db, long userId)
    {
        try
        {
            var balance = await StarsBalanceHelper.GetBalanceAsync(db, userId);
            await PushBalanceAsync(sender, userId, new TStarsAmount { Amount = balance });
        }
        catch { /* best-effort */ }
    }

    /// <summary>Push the current TON balance of a user to all their sessions.</summary>
    public static async Task PushTonBalanceAsync(IObjectMessageSender sender, IMongoDatabase db, long userId)
    {
        try
        {
            var balance = await TonBalanceHelper.GetBalanceAsync(db, userId);
            await PushBalanceAsync(sender, userId, new TStarsTonAmount { Amount = balance });
        }
        catch { /* best-effort */ }
    }

    private static Task PushBalanceAsync(IObjectMessageSender sender, long userId, IStarsAmount balance)
    {
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>
            {
                new TUpdateStarsBalance { Balance = balance }
            },
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };
        return sender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), updates);
    }

    /// <summary>
    /// Push <c>updateStarsRevenueStatus</c> for a channel/bot peer to the owner (and optionally
    /// additional channel admins who can view revenue).
    /// </summary>
    public static async Task PushChannelRevenueStatusAsync(
        IObjectMessageSender sender,
        IMongoDatabase db,
        long peerId,
        PeerType peerType,
        long ownerUserId,
        string currency,
        bool withdrawalEnabled = ChannelRevenueHelper.WithdrawalEnabled,
        IEnumerable<long>? additionalRecipients = null)
    {
        if (peerType != PeerType.Channel)
        {
            await PushBotRevenueStatusAsync(sender, db, peerId, currency, withdrawalEnabled);
            return;
        }

        try
        {
            var (current, currentNanos, overall, overallNanos) =
                await ChannelRevenueHelper.GetBalanceWithNanosAsync(db, peerId, currency);
            var status = new TStarsRevenueStatus
            {
                CurrentBalance = ChannelRevenueHelper.BuildAmount(currency, current, currentNanos),
                AvailableBalance = ChannelRevenueHelper.BuildAmount(currency, current, currentNanos),
                OverallRevenue = ChannelRevenueHelper.BuildAmount(currency, overall, overallNanos),
                WithdrawalEnabled = withdrawalEnabled,
            };

            var recipients = new HashSet<long>();
            if (ownerUserId > 0)
            {
                recipients.Add(ownerUserId);
            }

            if (additionalRecipients != null)
            {
                foreach (var adminId in additionalRecipients)
                {
                    if (adminId > 0)
                    {
                        recipients.Add(adminId);
                    }
                }
            }

            if (recipients.Count == 0)
            {
                return;
            }

            await PushRevenueStatusToRecipientsAsync(sender, new TPeerChannel { ChannelId = peerId }, status, recipients);
        }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// Push <c>updateStarsRevenueStatus</c> for a channel to its creator and all admins.
    /// </summary>
    public static Task PushChannelRevenueStatusAsync(
        IObjectMessageSender sender,
        IMongoDatabase db,
        IChannelReadModel channel,
        string currency,
        bool withdrawalEnabled = ChannelRevenueHelper.WithdrawalEnabled)
    {
        var admins = channel.AdminList?.Select(a => a.UserId);
        return PushChannelRevenueStatusAsync(
            sender, db, channel.ChannelId, PeerType.Channel, channel.CreatorId, currency, withdrawalEnabled, admins);
    }

    /// <summary>
    /// Push <c>updateStarsRevenueStatus</c> for a channel by looking up its creator and admins from
    /// <c>eventflow-channelreadmodel</c> (for services without <see cref="IQueryProcessor"/>).
    /// </summary>
    public static async Task PushChannelRevenueStatusByLookupAsync(
        IObjectMessageSender sender,
        IMongoDatabase db,
        long channelId,
        string currency,
        bool withdrawalEnabled = ChannelRevenueHelper.WithdrawalEnabled)
    {
        try
        {
            var doc = await db.GetCollection<MongoDB.Bson.BsonDocument>("eventflow-channelreadmodel")
                .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("ChannelId", channelId))
                .FirstOrDefaultAsync();
            if (doc == null)
            {
                return;
            }

            var creatorId = StarsBalanceHelper.ReadBsonLong(doc, "CreatorId");
            var admins = new List<long>();
            if (doc.TryGetValue("AdminList", out var adminList) && adminList.IsBsonArray)
            {
                foreach (var entry in adminList.AsBsonArray)
                {
                    if (entry.IsBsonDocument)
                    {
                        var adminId = StarsBalanceHelper.ReadBsonLong(entry.AsBsonDocument, "UserId");
                        if (adminId > 0)
                        {
                            admins.Add(adminId);
                        }
                    }
                }
            }

            await PushChannelRevenueStatusAsync(
                sender, db, channelId, PeerType.Channel, creatorId, currency, withdrawalEnabled, admins);
        }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// Push <c>updateStarsRevenueStatus</c> for a bot's Stars or TON wallet to its BotFather owner.
    /// No-ops silently when <paramref name="botUserId"/> has no recorded owner in <c>bot-owners</c>.
    /// </summary>
    public static async Task PushBotRevenueStatusAsync(
        IObjectMessageSender sender,
        IMongoDatabase db,
        long botUserId,
        string currency,
        bool withdrawalEnabled = ChannelRevenueHelper.WithdrawalEnabled)
    {
        try
        {
            var ownerDoc = await db.GetCollection<MongoDB.Bson.BsonDocument>("bot-owners")
                .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("BotId", botUserId))
                .FirstOrDefaultAsync();
            if (ownerDoc == null)
            {
                return;
            }

            var ownerId = StarsBalanceHelper.ReadBsonLong(ownerDoc, "OwnerId");
            if (ownerId <= 0)
            {
                return;
            }

            var isTon = currency == ChannelRevenueHelper.TonCurrency;
            var current = isTon
                ? await TonBalanceHelper.GetBalanceAsync(db, botUserId)
                : await StarsBalanceHelper.GetBalanceAsync(db, botUserId);
            var overall = isTon
                ? await TonBalanceHelper.GetOverallRevenueAsync(db, botUserId, current)
                : await StarsBalanceHelper.GetOverallRevenueAsync(db, botUserId);

            var status = new TStarsRevenueStatus
            {
                CurrentBalance = ChannelRevenueHelper.BuildAmount(currency, current),
                AvailableBalance = ChannelRevenueHelper.BuildAmount(currency, current),
                OverallRevenue = ChannelRevenueHelper.BuildAmount(currency, overall),
                WithdrawalEnabled = withdrawalEnabled,
            };

            await PushRevenueStatusToRecipientsAsync(sender, new TPeerUser { UserId = botUserId }, status, [ownerId]);
        }
        catch { /* best-effort */ }
    }

    private static async Task PushRevenueStatusToRecipientsAsync(
        IObjectMessageSender sender,
        IPeer peerTl,
        TStarsRevenueStatus status,
        IEnumerable<long> recipientUserIds)
    {
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>
            {
                new TUpdateStarsRevenueStatus { Peer = peerTl, Status = status }
            },
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };

        foreach (var recipientId in recipientUserIds)
        {
            await sender.PushMessageToPeerAsync(new Peer(PeerType.User, recipientId), updates);
        }
    }
}
