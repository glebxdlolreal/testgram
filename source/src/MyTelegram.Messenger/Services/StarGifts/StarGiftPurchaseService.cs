using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IStarGiftPurchaseService
{
    /// <summary>Loads a purchasable gift type and checks every precondition of buying it for <paramref name="recipient"/>.</summary>
    Task<StarGiftDocument> ValidateAsync(IRequestInput input, TInputInvoiceStarGift invoice, Peer recipient);

    /// <summary>Total Stars charged for the invoice (gift price, plus the upgrade when prepaid).</summary>
    long PriceOf(StarGiftDocument gift, TInputInvoiceStarGift invoice);

    /// <summary>Buys and delivers a gift (<c>inputInvoiceStarGift</c>).</summary>
    Task<IPaymentResult> SendAsync(IRequestInput input, TInputInvoiceStarGift invoice);

    /// <summary><c>payments.checkCanSendGift</c>.</summary>
    Task<ICheckCanSendGiftResult> CheckAsync(IRequestInput input, long giftId);

    /// <summary>How many more gifts of a per-user limited type the user may buy.</summary>
    Task<int?> PerUserRemainsAsync(long userId, StarGiftDocument gift);

    /// <summary>Catalogue extras (resale stats, variants, per-user remains) for a set of gift types.</summary>
    Task<Dictionary<long, StarGiftTlExtras>> ExtrasAsync(long userId, IReadOnlyCollection<StarGiftDocument> gifts);

    Task<Peer> ResolveRecipientAsync(IRequestInput input, IInputPeer peer);
}

/// <summary>
/// Buying and delivering Telegram Gifts. Both payment entry points (<c>payments.sendStarsForm</c>,
/// which official clients use, and <c>payments.sendPaymentForm</c>) settle through here so the two can
/// never disagree about what is allowed.
/// See https://corefork.telegram.org/api/gifts#sending-gifts
/// </summary>
public sealed class StarGiftPurchaseService(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IPrivacyAppService privacyAppService,
    IMessageAppService messageAppService,
    IObjectMessageSender objectMessageSender,
    ILogger<StarGiftPurchaseService> logger,
    IAppConfigHelper? appConfigHelper = null) : IStarGiftPurchaseService, ITransientDependency
{
    private IMongoCollection<StarGiftDocument> Gifts => mongoDatabase.GetCollection<StarGiftDocument>("star-gifts");
    private IMongoCollection<SavedStarGiftDocument> Saved => mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");

    public long PriceOf(StarGiftDocument gift, TInputInvoiceStarGift invoice) =>
        gift.Stars + (invoice.IncludeUpgrade && gift.UpgradeStars is > 0 ? gift.UpgradeStars.Value : 0);

    public async Task<Peer> ResolveRecipientAsync(IRequestInput input, IInputPeer peer)
    {
        var recipient = peerHelper.GetPeer(peer, input.UserId);
        if (recipient.PeerType == PeerType.Self)
        {
            recipient = new Peer(PeerType.User, input.UserId);
        }

        switch (recipient.PeerType)
        {
            case PeerType.User when recipient.PeerId == input.UserId:
                return recipient;
            case PeerType.User:
            {
                var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(recipient.PeerId));
                if (user == null || PeerKindHelper.IsSystemUserId(recipient.PeerId))
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                return recipient;
            }
            case PeerType.Channel:
            {
                // Only channels (channelFull.stargifts_available) can receive gifts, not groups.
                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(recipient.PeerId));
                if (channel == null || !channel.Broadcast)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                return recipient;
            }
            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return recipient;
        }
    }

    public async Task<StarGiftDocument> ValidateAsync(IRequestInput input, TInputInvoiceStarGift invoice, Peer recipient)
    {
        if (StarGiftLimits.IsBlocked(appConfigHelper))
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var gift = await Gifts.Find(d => d.GiftId == invoice.GiftId).FirstOrDefaultAsync();
        if (gift == null || gift.Hidden)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var now = DateTime.UtcNow.ToTimestamp();
        // Auction gifts are only distributed through their auction; locked gifts are not on sale yet.
        if (gift!.IsAuction || gift.LockedUntilDate > now)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        if (gift.SoldOut || (gift.Limited && gift.AvailabilityRemains is <= 0))
        {
            RpcErrors.RpcErrors400.StargiftUsageLimited.ThrowRpcError();
        }

        if (await PerUserRemainsAsync(input.UserId, gift) is <= 0)
        {
            RpcErrors.RpcErrors400.StargiftUserUsageLimited.ThrowRpcError();
        }

        if (invoice.IncludeUpgrade && gift.UpgradeStars is not > 0)
        {
            RpcErrors.RpcErrors400.StargiftUpgradeUnavailable.ThrowRpcError();
        }

        if (gift.RequirePremium)
        {
            var sender = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
            if (sender?.Premium != true)
            {
                RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
            }
        }

        if (invoice.Message is TTextWithEntities { Text: { } text } && text.Length > StarGiftLimits.GetMessageLengthMax(appConfigHelper))
        {
            RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
        }

        if (recipient.PeerType == PeerType.User && recipient.PeerId != input.UserId)
        {
            var gps = await queryProcessor.ProcessAsync(new GetGlobalPrivacySettingsQuery(recipient.PeerId));
            if (gps != null && (gift.Limited ? gps.DisallowLimitedStargifts : gps.DisallowUnlimitedStargifts))
            {
                RpcErrors.RpcErrors403.UserPrivacyRestricted.ThrowRpcError();
            }

            // A comment must not bypass the recipient's paid-message price.
            if (!string.IsNullOrEmpty((invoice.Message as TTextWithEntities)?.Text) && (gps?.NoncontactPeersPaidStars ?? 0) > 0)
            {
                StarGiftErrors.Throw("STARGIFT_MESSAGE_NOT_ALLOWED");
            }
        }

        return gift;
    }

    public async Task<int?> PerUserRemainsAsync(long userId, StarGiftDocument gift)
    {
        if (!gift.LimitedPerUser || gift.PerUserTotal is not > 0)
        {
            return null;
        }

        var counter = await mongoDatabase.GetCollection<BsonDocument>("counters")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", PerUserCounterId(gift.GiftId, userId))).FirstOrDefaultAsync();
        var bought = counter == null ? 0 : counter["seq"].ToInt32();
        return Math.Max(0, gift.PerUserTotal.Value - bought);
    }

    public async Task<Dictionary<long, StarGiftTlExtras>> ExtrasAsync(long userId, IReadOnlyCollection<StarGiftDocument> gifts)
    {
        var ids = gifts.Select(g => g.GiftId).ToList();
        // The catalogue shares one TL flag for count and floor. Quote TON in Stars for
        // display only, leaving the actual listing currency and checkout amount intact.
        var starsPerNanoton = UniqueStarGiftHelper.StarsPerNanoton(appConfigHelper);
        var resale = await mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
            .Aggregate()
            .Match(StarGiftResaleService.Listings(ids))
            .Group(d => d.GiftId, g => new
            {
                GiftId = g.Key,
                Count = g.Count(),
                Min = g.Min(x => x.ResellStars > 0 && !x.ResaleTonOnly
                    ? x.ResellStars : (long)Math.Ceiling(x.ResellTon * starsPerNanoton))
            })
            .ToListAsync();
        var resaleById = resale.ToDictionary(r => r.GiftId);

        var upgradeIds = gifts.Where(g => g.UpgradeStars is > 0).Select(g => g.GiftId).ToArray();
        var entries = upgradeIds.Length == 0 ? [] : await UpgradeAttributeHelper.LoadAsync(mongoDatabase, upgradeIds, includeCraft: false);
        var keys = gifts.Where(g => g.LimitedPerUser && g.PerUserTotal > 0).Select(g => PerUserCounterId(g.GiftId, userId)).ToArray();
        var counts = keys.Length == 0 ? [] : (await mongoDatabase.GetCollection<BsonDocument>("counters")
            .Find(Builders<BsonDocument>.Filter.In("_id", keys)).ToListAsync()).ToDictionary(d => d["_id"].AsString, d => d["seq"].ToInt32());
        var result = new Dictionary<long, StarGiftTlExtras>();
        foreach (var gift in gifts)
        {
            resaleById.TryGetValue(gift.GiftId, out var r);
            var variants = gift.UpgradeStars is > 0 ? Math.Max(1, UpgradeAttributeHelper.Pool(entries, "model", gift.GiftId).Count) : 0;
            var bought = counts.GetValueOrDefault(PerUserCounterId(gift.GiftId, userId));
            result[gift.GiftId] = new StarGiftTlExtras(
                gift.LimitedPerUser && gift.PerUserTotal is > 0 ? Math.Max(0, gift.PerUserTotal.Value - bought) : null,
                r == null ? null : (long)r.Count,
                r?.Min,
                variants > 0 ? variants : null);
        }

        return result;
    }

    public async Task<ICheckCanSendGiftResult> CheckAsync(IRequestInput input, long giftId)
    {
        var gift = await Gifts.Find(g => g.GiftId == giftId).FirstOrDefaultAsync();
        if (gift == null || gift.Hidden)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var now = DateTime.UtcNow.ToTimestamp();
        if (gift!.LockedUntilDate is { } locked && locked > now)
        {
            return Fail($"This gift will be available on {DateTimeOffset.FromUnixTimeSeconds(locked):d MMM yyyy HH:mm} UTC.");
        }

        if (gift.IsAuction)
        {
            return Fail("This gift is distributed through an auction.");
        }

        if (gift.SoldOut || (gift.Limited && gift.AvailabilityRemains is <= 0))
        {
            return Fail("This gift is sold out.");
        }

        if (await PerUserRemainsAsync(input.UserId, gift) is <= 0)
        {
            return Fail($"You have already bought {gift.PerUserTotal} gifts of this type.");
        }

        return new TCheckCanSendGiftResultOk();

        static TCheckCanSendGiftResultFail Fail(string reason) => new()
        {
            Reason = new TTextWithEntities { Text = reason, Entities = new TVector<IMessageEntity>() }
        };
    }

    public async Task<IPaymentResult> SendAsync(IRequestInput input, TInputInvoiceStarGift invoice)
    {
        var recipient = await ResolveRecipientAsync(input, invoice.Peer);
        var gift = await ValidateAsync(input, invoice, recipient);
        var total = PriceOf(gift, invoice);

        // Take the Stars first, atomically: everything after this either succeeds or is rolled back.
        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, total))
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        var reservedSupply = false;
        var reservedPerUser = false;
        try
        {
            if (gift.Limited)
            {
                var updated = await Gifts.FindOneAndUpdateAsync(
                    Builders<StarGiftDocument>.Filter.Eq(d => d.GiftId, gift.GiftId) &
                    Builders<StarGiftDocument>.Filter.Gt(d => d.AvailabilityRemains, 0),
                    Builders<StarGiftDocument>.Update.Inc(d => d.AvailabilityRemains, -1),
                    new FindOneAndUpdateOptions<StarGiftDocument> { ReturnDocument = ReturnDocument.After });
                if (updated == null)
                {
                    RpcErrors.RpcErrors400.StargiftUsageLimited.ThrowRpcError();
                }

                reservedSupply = true;
                var now = DateTime.UtcNow.ToTimestamp();
                await Gifts.UpdateOneAsync(
                    Builders<StarGiftDocument>.Filter.Eq(d => d.GiftId, gift.GiftId) & Builders<StarGiftDocument>.Filter.Eq(d => d.FirstSaleDate, null),
                    Builders<StarGiftDocument>.Update.Set(d => d.FirstSaleDate, now));
                await Gifts.UpdateOneAsync(Builders<StarGiftDocument>.Filter.Eq(d => d.GiftId, gift.GiftId),
                    Builders<StarGiftDocument>.Update.Set(d => d.LastSaleDate, now).Set(d => d.SoldOut, updated!.AvailabilityRemains <= 0));
                gift = updated;
                gift.LastSaleDate = now;
                gift.FirstSaleDate ??= now;
                gift.SoldOut = updated.AvailabilityRemains <= 0;
            }

            if (gift.LimitedPerUser && gift.PerUserTotal is > 0)
            {
                if (!await TryCountPerUserPurchaseAsync(input.UserId, gift))
                {
                    RpcErrors.RpcErrors400.StargiftUserUsageLimited.ThrowRpcError();
                }

                reservedPerUser = true;
            }
        }
        catch
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, total);
            if (reservedSupply)
            {
                await Gifts.UpdateOneAsync(Builders<StarGiftDocument>.Filter.Eq(d => d.GiftId, gift.GiftId),
                    Builders<StarGiftDocument>.Update.Inc(d => d.AvailabilityRemains, 1).Set(d => d.SoldOut, false));
            }

            if (reservedPerUser)
            {
                await UncountPerUserPurchaseAsync(input.UserId, gift.GiftId);
            }

            throw;
        }

        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -total, gift: true,
            title: gift.Title,
            peerUserId: recipient.PeerType == PeerType.User ? recipient.PeerId : null,
            peerChannelId: recipient.PeerType == PeerType.Channel ? recipient.PeerId : null);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);

        await DeliverAsync(input, gift, recipient, invoice.HideName, invoice.Message as TTextWithEntities,
            invoice.IncludeUpgrade && gift.UpgradeStars is > 0);

        logger.LogInformation("Star gift {GiftId} sent from {From} to {PeerType}:{To} for {Stars} stars (prepaid upgrade: {Prepaid})",
            gift.GiftId, input.UserId, recipient.PeerType, recipient.PeerId, total, invoice.IncludeUpgrade);

        // The service message reaches every participant through the usual push once it is created.
        return new TPaymentResult
        {
            Updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(), Users = new TVector<IUser>(), Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(), Seq = 0
            }
        };
    }

    /// <summary>
    /// Stores the received gift and sends its <c>messageActionStarGift</c>. The stored gift is written
    /// before the message so the query server can anchor it to the created message ids.
    /// </summary>
    private async Task DeliverAsync(IRequestInput input, StarGiftDocument gift, Peer recipient, bool hideName,
        TTextWithEntities? message, bool prepaidUpgrade)
    {
        var isChannel = recipient.PeerType == PeerType.Channel;
        var now = DateTime.UtcNow.ToTimestamp();
        var randomId = Random.Shared.NextInt64(1, long.MaxValue);
        var upgradable = gift.UpgradeStars is > 0;
        var saved = await IsAutoSavedAsync(input.UserId, recipient);
        var prepaidUpgradeHash = upgradable && !prepaidUpgrade ? Guid.NewGuid().ToString("N") : null;

        var doc = new SavedStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerUserId = isChannel ? 0 : recipient.PeerId,
            OwnerChannelId = isChannel ? recipient.PeerId : 0,
            FromUserId = input.UserId,
            GiftId = gift.GiftId,
            Stars = gift.Stars,
            ConvertStars = gift.ConvertStars,
            UpgradeStars = gift.UpgradeStars,
            PrepaidUpgrade = prepaidUpgrade,
            PrepaidUpgradeHash = prepaidUpgradeHash,
            NameHidden = hideName,
            Saved = saved,
            Date = now,
            MessageText = string.IsNullOrEmpty(message?.Text) ? null : message!.Text,
            MessageEntities = string.IsNullOrEmpty(message?.Text) ? null : message!.Entities,
            RandomId = randomId,
            MessageRandomId = randomId,
            MessagePeerUserId = isChannel ? 0 : input.UserId,
            DocumentId = gift.DocumentId,
            DocumentAccessHash = gift.DocumentAccessHash,
            FileReference = gift.FileReference,
            DocumentDate = gift.DocumentDate,
            MimeType = gift.MimeType,
            DocumentSize = gift.DocumentSize,
            DcId = gift.DcId,
        };
        await Saved.InsertOneAsync(doc);

        var action = BuildReceivedAction(doc, gift, recipient, saved);

        if (isChannel)
        {
            await NotifyChannelAdminsAsync(recipient.PeerId, action);
            return;
        }

        await messageAppService.SendMessageAsync([new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            recipient,
            string.Empty,
            randomId,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action)]);
    }

    public static TMessageActionStarGift BuildReceivedAction(SavedStarGiftDocument doc, StarGiftDocument gift, Peer recipient, bool saved) => new()
    {
        Gift = StarGiftTlBuilder.FromGift(gift),
        NameHidden = doc.NameHidden,
        Saved = saved,
        CanUpgrade = gift.UpgradeStars is > 0,
        ConvertStars = doc.ConvertStars > 0 ? doc.ConvertStars : null,
        // Only an already paid upgrade is announced: Android adds upgrade_stars to the gift value.
        UpgradeStars = doc.PrepaidUpgrade ? doc.UpgradeStars : null,
        PrepaidUpgrade = false,
        PrepaidUpgradeHash = doc.PrepaidUpgradeHash,
        Message = doc.MessageText == null
            ? null
            : new TTextWithEntities { Text = doc.MessageText, Entities = doc.MessageEntities ?? new TVector<IMessageEntity>() },
        // The recipient always sees the sender; name_hidden only hides it on the profile.
        FromId = new TPeerUser { UserId = doc.FromUserId },
        Peer = recipient.PeerType == PeerType.Channel ? new TPeerChannel { ChannelId = recipient.PeerId } : null,
        SavedId = recipient.PeerType == PeerType.Channel ? doc.RandomId : null,
    };

    /// <summary>Admins learn about a channel gift from the service notifications chat, unless they opted out.</summary>
    private async Task NotifyChannelAdminsAsync(long channelId, IMessageAction action)
    {
        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(channelId));
        if (channel == null) return;

        var adminIds = channel.AdminList.Where(a => a.AdminRights.PostMessages).Select(a => a.UserId)
            .Append(channel.CreatorId).Where(id => id > 0).Distinct().ToList();
        var disabled = (await mongoDatabase.GetCollection<BsonDocument>(StarGiftChannelNotifications.CollectionName)
                .Find(Builders<BsonDocument>.Filter.Eq("channel_id", channelId) & Builders<BsonDocument>.Filter.Eq("enabled", false))
                .ToListAsync())
            .Select(d => d["user_id"].ToInt64()).ToHashSet();

        foreach (var adminId in adminIds.Where(id => !disabled.Contains(id)))
        {
            await messageAppService.SendMessageAsync([new SendMessageInput(
                RequestInfo.Empty with
                {
                    UserId = MyTelegramConsts.NotificationServiceUserId,
                    Layer = MyTelegramConsts.Layer,
                    Date = DateTime.UtcNow.ToTimestamp(),
                    RequestId = Guid.NewGuid()
                },
                MyTelegramConsts.NotificationServiceUserId,
                new Peer(PeerType.User, adminId),
                string.Empty,
                Random.Shared.NextInt64(1, long.MaxValue),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: action)]);
        }
    }

    /// <summary>Whether the gift lands on the recipient's profile right away (<c>privacyKeyStarGiftsAutoSave</c>).</summary>
    private async Task<bool> IsAutoSavedAsync(long senderUserId, Peer recipient)
    {
        if (recipient.PeerType != PeerType.User)
        {
            return false;
        }

        if (recipient.PeerId == senderUserId)
        {
            return true;
        }

        var autoSave = true;
        await privacyAppService.ApplyPrivacyAsync(senderUserId, recipient.PeerId, _ => autoSave = false,
            [PrivacyType.StarGiftsAutoSave]);
        return autoSave;
    }

    private static string PerUserCounterId(long giftId, long userId) => $"star-gift-bought-{giftId}-{userId}";

    private async Task<bool> TryCountPerUserPurchaseAsync(long userId, StarGiftDocument gift)
    {
        var counters = mongoDatabase.GetCollection<BsonDocument>("counters");
        var id = PerUserCounterId(gift.GiftId, userId);
        try
        {
            var updated = await counters.FindOneAndUpdateAsync(
                Builders<BsonDocument>.Filter.Eq("_id", id) & Builders<BsonDocument>.Filter.Lt("seq", gift.PerUserTotal!.Value),
                Builders<BsonDocument>.Update.Inc("seq", 1),
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
            return updated != null;
        }
        catch (MongoCommandException ex) when (ex.Code == 11000)
        {
            // The counter exists and is already at the limit: the upsert collided with it.
            return false;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    private Task UncountPerUserPurchaseAsync(long userId, long giftId) =>
        mongoDatabase.GetCollection<BsonDocument>("counters").UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", PerUserCounterId(giftId, userId)),
            Builders<BsonDocument>.Update.Inc("seq", -1));
}

/// <summary>Per-admin preference of <c>payments.toggleChatStarGiftNotifications</c>.</summary>
public static class StarGiftChannelNotifications
{
    public const string CollectionName = "chat_star_gift_notifications";
}
