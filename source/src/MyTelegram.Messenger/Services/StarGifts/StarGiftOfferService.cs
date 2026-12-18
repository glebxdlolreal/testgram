using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IStarGiftOfferService
{
    Task<IUpdates?> SendAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestSendStarGiftOffer obj);
    Task<IUpdates?> ResolveAsync(IRequestInput input, int offerMsgId, bool decline);

    /// <summary>Declines every offer whose time ran out, refunding the reserved amount.</summary>
    Task<int> ExpireDueAsync();
}

/// <summary>
/// Purchase offers for collectible gifts. The offered amount is reserved when the offer is made and
/// refunded in full if it is declined or expires; accepting hands the gift to the buyer.
/// See https://corefork.telegram.org/api/gifts#collectible-gift-purchase-offers
/// </summary>
public sealed class StarGiftOfferService(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IPaidMessagesPolicyService paidMessagesPolicy,
    IMessageAppService messageAppService,
    IObjectMessageSender objectMessageSender,
    IStarGiftCollectibleService collectibles,
    IStarGiftMessageService messages,
    ILogger<StarGiftOfferService> logger,
    IAppConfigHelper? appConfigHelper = null) : IStarGiftOfferService, ITransientDependency
{
    /// <summary><c>ton_usd_rate</c> from the client configuration.</summary>
    internal const double TonUsdRate = 3.5293105384415675;

    private IMongoCollection<StarGiftOfferDocument> Offers => mongoDatabase.GetCollection<StarGiftOfferDocument>("star-gift-offers");
    private IMongoCollection<UniqueStarGiftDocument> Uniques => mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts");

    private static int Now => DateTime.UtcNow.ToTimestamp();

    public async Task<IUpdates?> SendAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestSendStarGiftOffer obj)
    {
        var unique = await Uniques.Find(d => d.Slug == obj.Slug).FirstOrDefaultAsync();
        if (unique == null)
        {
            RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
        }

        if (unique!.Burned || unique.IncidentHoldUntil > Now || unique.OfferMinStars <= 0 || unique.OwnerUserId <= 0 || unique.OwnerUserId == input.UserId)
        {
            StarGiftErrors.Throw("STARGIFT_OFFER_NOT_ALLOWED");
        }

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType != PeerType.User || peer.PeerId != unique.OwnerUserId)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (!StarGiftLimits.OfferDurations.Contains(obj.Duration))
        {
            StarGiftErrors.Throw("STARGIFT_OFFER_INVALID");
        }

        var (ton, amount) = obj.Price switch
        {
            TStarsTonAmount t => (true, t.Amount),
            TStarsAmount s when s.Nanos == 0 => (false, s.Amount),
            TStarsAmount => (false, -1L),
            _ => (false, -1L)
        };
        if (amount <= 0)
        {
            StarGiftErrors.Throw(ton ? "INPUT_STARS_NANOS_INVALID" : "INPUT_STARS_AMOUNT_INVALID");
        }

        var starsSellRate = appConfigHelper?.GetInt64Value("stars_usd_sell_rate_x1000", UniqueStarGiftHelper.StarsUsdSellRateX1000)
                            ?? UniqueStarGiftHelper.StarsUsdSellRateX1000;
        var tonUsdRate = appConfigHelper?.GetDoubleValue("ton_usd_rate", TonUsdRate) ?? TonUsdRate;
        if (tonUsdRate <= 0) tonUsdRate = TonUsdRate;
        var min = ton ? (long)(unique.OfferMinStars * (starsSellRate / 1000.0) / 100.0 / tonUsdRate * 1_000_000_000) : unique.OfferMinStars;
        var max = ton ? StarGiftLimits.GetResaleTonMax(appConfigHelper) : StarGiftLimits.GetResaleStarsMax(appConfigHelper);
        if (amount < min) StarGiftErrors.Throw("RESELL_STARS_TOO_FEW");
        if (amount > max) StarGiftErrors.Throw("RESELL_STARS_TOO_MUCH");

        if (await Offers.Find(o => o.SenderUserId == input.UserId && o.RandomId == obj.RandomId).AnyAsync())
        {
            // Same random_id: the offer was already made (network retry).
            return Empty();
        }

        // Match the sender-specific price advertised by users.getFullUser before reserving funds.
        var messagePrice = await paidMessagesPolicy.GetRequiredStarsToSendAsync(input.UserId, unique.OwnerUserId) ?? 0;
        if (messagePrice > 0 && (obj.AllowPaidStars ?? 0) < messagePrice)
        {
            RpcErrors.RpcErrors403.AllowPaymentRequiredX.ThrowRpcError((int)messagePrice);
        }

        var reserved = ton
            ? await TonBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, amount)
            : await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, amount + messagePrice);
        if (!reserved)
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        if (ton && messagePrice > 0 && !await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, messagePrice))
        {
            await TonBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, amount);
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        if (messagePrice > 0)
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, unique.OwnerUserId, messagePrice);
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, unique.OwnerUserId, messagePrice, paidMessages: 1, peerUserId: input.UserId);
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -messagePrice, paidMessages: 1, peerUserId: unique.OwnerUserId);
        }

        await AddTransactionAsync(input.UserId, ton, -amount, unique, unique.OwnerUserId, refund: false);
        await PushBalanceAsync(input.UserId, ton);

        var expiresAt = Now + obj.Duration;
        await Offers.InsertOneAsync(new StarGiftOfferDocument
        {
            Id = ObjectId.GenerateNewId(),
            SenderUserId = input.UserId,
            RecipientUserId = unique.OwnerUserId,
            Slug = unique.Slug,
            PriceAmount = amount,
            Ton = ton,
            PaidMessageStars = messagePrice,
            ExpiresAt = expiresAt,
            RandomId = obj.RandomId,
            Date = Now,
        });

        await messageAppService.SendMessageAsync([new SendMessageInput(
            input.ToRequestInfo(),
            input.UserId,
            new Peer(PeerType.User, unique.OwnerUserId),
            string.Empty,
            obj.RandomId,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: new TMessageActionStarGiftPurchaseOffer
            {
                Gift = UniqueStarGiftHelper.ToTl(unique),
                Price = Price(ton, amount),
                ExpiresAt = expiresAt
            })]);
        return null;
    }

    public async Task<IUpdates?> ResolveAsync(IRequestInput input, int offerMsgId, bool decline)
    {
        var offer = await Offers.Find(o => o.MessageId == offerMsgId && o.RecipientUserId == input.UserId && !o.Resolved).FirstOrDefaultAsync();
        if (offer == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (offer!.ExpiresAt <= Now)
        {
            await ExpireAsync(offer);
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var unique = await Uniques.Find(d => d.Slug == offer.Slug).FirstOrDefaultAsync();
        if (!decline && (unique == null || unique.Burned || unique.OwnerUserId != input.UserId))
        {
            StarGiftErrors.OwnerInvalid();
        }

        if (!decline) unique!.EnsureMovable();
        if ((await Offers.UpdateOneAsync(o => o.Id == offer.Id && !o.Resolved,
                Builders<StarGiftOfferDocument>.Update.Set(o => o.Resolved, true))).ModifiedCount == 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var giftTl = unique == null ? null : UniqueStarGiftHelper.ToTl(unique);

        if (decline)
        {
            await RefundAsync(offer, unique);
            await MarkOfferAsync(offer, declined: true);
            if (giftTl == null) return Empty();
            await SendAsync(input.ToRequestInfo(), input.UserId, offer.SenderUserId, new TMessageActionStarGiftPurchaseOfferDeclined
            {
                Gift = giftTl,
                Price = Price(offer.Ton, offer.PriceAmount)
            });
            return null;
        }

        var randomId = await collectibles.MoveToBuyerAsync(unique!, offer.SenderUserId, offer.Ton ? 0 : offer.PriceAmount);
        var share = StarGiftLimits.SellerShare(offer.PriceAmount, offer.Ton, appConfigHelper);
        if (offer.Ton)
        {
            await TonBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, share);
            await Uniques.UpdateOneAsync(d => d.Id == unique!.Id, Builders<UniqueStarGiftDocument>.Update.Set(d => d.LastResaleTon, offer.PriceAmount));
        }
        else
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, share);
            await Uniques.UpdateOneAsync(d => d.Id == unique!.Id, Builders<UniqueStarGiftDocument>.Update.Set(d => d.LastResaleStars, offer.PriceAmount));
        }

        await AddTransactionAsync(input.UserId, offer.Ton, share, unique!, offer.SenderUserId, refund: false);
        await PushBalanceAsync(input.UserId, offer.Ton);
        await MarkOfferAsync(offer, declined: false);

        // The buyer receives the gift in the chat with the seller.
        await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(mongoDatabase, [unique!]);
        await SendAsync(input.ToRequestInfo(), input.UserId, offer.SenderUserId, new TMessageActionStarGiftUnique
        {
            FromOffer = true,
            Transferred = true,
            Saved = true,
            Gift = UniqueStarGiftHelper.ToTl(unique!),
            FromId = new TPeerUser { UserId = input.UserId },
            ResaleAmount = Price(offer.Ton, offer.PriceAmount),
            TransferStars = unique!.TransferStars,
            CanCraftAt = UniqueStarGiftHelper.CanCraftAt(unique),
        }, randomId);
        return null;
    }

    public async Task<int> ExpireDueAsync()
    {
        var due = await Offers.Find(o => !o.Resolved && o.ExpiresAt <= Now).Limit(100).ToListAsync();
        foreach (var offer in due)
        {
            try
            {
                await ExpireAsync(offer);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not expire star gift offer {OfferId}", offer.Id);
            }
        }

        return due.Count;
    }

    private async Task ExpireAsync(StarGiftOfferDocument offer)
    {
        if ((await Offers.UpdateOneAsync(o => o.Id == offer.Id && !o.Resolved,
                Builders<StarGiftOfferDocument>.Update.Set(o => o.Resolved, true))).ModifiedCount == 0)
        {
            return;
        }

        var unique = await Uniques.Find(d => d.Slug == offer.Slug).FirstOrDefaultAsync();
        await RefundAsync(offer, unique);
        await MarkOfferAsync(offer, declined: true);
        if (unique == null) return;

        await SendAsync(RequestInfo.Empty with
        {
            UserId = offer.RecipientUserId,
            Layer = MyTelegramConsts.Layer,
            Date = Now,
            RequestId = Guid.NewGuid()
        }, offer.RecipientUserId, offer.SenderUserId, new TMessageActionStarGiftPurchaseOfferDeclined
        {
            Expired = true,
            Gift = UniqueStarGiftHelper.ToTl(unique),
            Price = Price(offer.Ton, offer.PriceAmount)
        });
    }

    private async Task RefundAsync(StarGiftOfferDocument offer, UniqueStarGiftDocument? unique)
    {
        if (offer.Ton) await TonBalanceHelper.AddBalanceAsync(mongoDatabase, offer.SenderUserId, offer.PriceAmount);
        else await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, offer.SenderUserId, offer.PriceAmount);
        if (unique != null)
        {
            await AddTransactionAsync(offer.SenderUserId, offer.Ton, offer.PriceAmount, unique, offer.RecipientUserId, refund: true);
        }

        await PushBalanceAsync(offer.SenderUserId, offer.Ton);
    }

    /// <summary>Flags both copies of the offer message as accepted or declined.</summary>
    private async Task MarkOfferAsync(StarGiftOfferDocument offer, bool declined)
    {
        IMessageAction? Mark(IMessageAction action)
        {
            if (action is not TMessageActionStarGiftPurchaseOffer a) return null;
            a.Declined = declined;
            a.Accepted = !declined;
            return a;
        }

        await messages.UpdateActionAsync(offer.RecipientUserId, offer.MessageId, Mark);
        await messages.UpdateActionAsync(offer.SenderUserId, offer.SenderMessageId, Mark);
    }

    private Task SendAsync(RequestInfo requestInfo, long fromUserId, long toUserId, IMessageAction action, long? randomId = null) =>
        messageAppService.SendMessageAsync([new SendMessageInput(
            requestInfo,
            fromUserId,
            new Peer(PeerType.User, toUserId),
            string.Empty,
            randomId ?? Random.Shared.NextInt64(1, long.MaxValue),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action)]);

    private Task AddTransactionAsync(long userId, bool ton, long amount, UniqueStarGiftDocument unique, long peerUserId, bool refund) => ton
        ? TonBalanceHelper.AddTransactionAsync(mongoDatabase, userId, amount, gift: true, refund: refund, peerUserId: peerUserId,
            title: $"{unique.Title} #{unique.Num}")
        : StarsBalanceHelper.AddTransactionAsync(mongoDatabase, userId, amount, gift: true, offer: true, refund: refund,
            peerUserId: peerUserId, stargiftSlug: unique.Slug, title: $"{unique.Title} #{unique.Num}");

    private Task PushBalanceAsync(long userId, bool ton) => ton
        ? BalancePushHelper.PushTonBalanceAsync(objectMessageSender, mongoDatabase, userId)
        : BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, userId);

    private static IStarsAmount Price(bool ton, long amount) =>
        ton ? new TStarsTonAmount { Amount = amount } : new TStarsAmount { Amount = amount, Nanos = 0 };

    private static TUpdates Empty() => new()
    {
        Updates = new TVector<IUpdate>(), Users = new TVector<IUser>(), Chats = new TVector<IChat>(), Date = Now, Seq = 0
    };
}
