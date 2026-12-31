using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IStarGiftCollectibleService
{
    /// <summary>Price of upgrading a received gift through the payment form (0 when already prepaid).</summary>
    Task<long> UpgradePriceAsync(IRequestInput input, IInputSavedStarGift inputGift);

    /// <summary>
    /// Upgrades a received gift. Returns null when the RPC result is sent by the upgrade message
    /// itself (the message carries the new collectible, which is what clients read from the result).
    /// </summary>
    Task<IUpdates?> UpgradeAsync(IRequestInput input, IInputSavedStarGift inputGift, bool keepOriginalDetails, bool viaPaymentForm);

    Task<long> PrepaidUpgradePriceAsync(IRequestInput input, IInputPeer peer, string hash);
    Task<IUpdates?> PrepayUpgradeAsync(IRequestInput input, IInputPeer peer, string hash);

    Task<long> DropOriginalDetailsPriceAsync(IRequestInput input, IInputSavedStarGift inputGift);
    Task<IUpdates> DropOriginalDetailsAsync(IRequestInput input, IInputSavedStarGift inputGift);

    Task<long> TransferPriceAsync(IRequestInput input, IInputSavedStarGift inputGift);
    Task<IUpdates?> TransferAsync(IRequestInput input, IInputSavedStarGift inputGift, IInputPeer toPeer, bool viaPaymentForm, long? quotedFee = null);

    Task<(UniqueStarGiftDocument Gift, long Price, bool Ton)> ResalePriceAsync(IRequestInput input, string slug, bool ton);
    Task<IUpdates?> BuyResaleAsync(IRequestInput input, TInputInvoiceStarGiftResale invoice, long quotedPrice, bool quotedTon);

    Task<IUpdates?> CraftAsync(IRequestInput input, IList<IInputSavedStarGift> inputGifts);

    /// <summary>Hands a user-owned collectible to a buyer (accepted purchase offer); returns the delivering random_id.</summary>
    Task<long> MoveToBuyerAsync(UniqueStarGiftDocument unique, long buyerUserId, long priceStars);
}

/// <summary>
/// Collectible gifts: upgrade, prepaid upgrades, original details, transfer, resale and crafting.
/// See https://corefork.telegram.org/api/gifts#collectible-gifts
/// </summary>
public sealed class StarGiftCollectibleService(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IPrivacyAppService privacyAppService,
    IMessageAppService messageAppService,
    IObjectMessageSender objectMessageSender,
    IStarGiftAccessService access,
    IStarGiftMessageService messages,
    IChatThemeService chatThemeService,
    ILogger<StarGiftCollectibleService> logger,
    IAppConfigHelper? appConfigHelper = null) : IStarGiftCollectibleService, ITransientDependency
{
    private IMongoCollection<SavedStarGiftDocument> Saved => mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
    private IMongoCollection<UniqueStarGiftDocument> Uniques => mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts");
    private IMongoCollection<StarGiftDocument> Types => mongoDatabase.GetCollection<StarGiftDocument>("star-gifts");

    private static int Now => DateTime.UtcNow.ToTimestamp();

    private static TUpdates EmptyUpdates(params IUpdate[] updates) => new()
    {
        Updates = new TVector<IUpdate>(updates), Users = new TVector<IUser>(), Chats = new TVector<IChat>(), Date = Now, Seq = 0
    };

    // ---------------------------------------------------------------- upgrade

    private async Task<(SavedStarGiftDocument Gift, StarGiftOwner Owner, StarGiftDocument Type)> ResolveUpgradableAsync(
        IRequestInput input, IInputSavedStarGift inputGift)
    {
        var (gift, owner) = await access.ResolveSavedAsync(input, inputGift);
        if (gift.IsUnique)
        {
            RpcErrors.RpcErrors400.StargiftAlreadyUpgraded.ThrowRpcError();
        }

        if (gift.Converted)
        {
            RpcErrors.RpcErrors400.StargiftAlreadyConverted.ThrowRpcError();
        }

        var type = await Types.Find(d => d.GiftId == gift.GiftId).FirstOrDefaultAsync();
        if (type?.UpgradeStars is not > 0)
        {
            RpcErrors.RpcErrors400.StargiftUpgradeUnavailable.ThrowRpcError();
        }

        return (gift, owner, type!);
    }

    public async Task<long> UpgradePriceAsync(IRequestInput input, IInputSavedStarGift inputGift)
    {
        var (gift, _, type) = await ResolveUpgradableAsync(input, inputGift);
        return gift.PrepaidUpgrade ? 0 : type.UpgradeStars!.Value;
    }

    public async Task<IUpdates?> UpgradeAsync(IRequestInput input, IInputSavedStarGift inputGift, bool keepOriginalDetails, bool viaPaymentForm)
    {
        var (gift, owner, type) = await ResolveUpgradableAsync(input, inputGift);

        long charged = 0;
        if (!gift.PrepaidUpgrade)
        {
            // payments.upgradeStarGift is only for upgrades someone already paid for.
            if (!viaPaymentForm)
            {
                RpcErrors.RpcErrors400.PaymentRequired.ThrowRpcError();
            }

            charged = type.UpgradeStars!.Value;
            if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, charged))
            {
                RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
            }
        }

        // Claim the gift so the same gift cannot be upgraded twice concurrently.
        var claimed = await Saved.FindOneAndDeleteAsync(Builders<SavedStarGiftDocument>.Filter.Eq(d => d.Id, gift.Id) &
                                                        Builders<SavedStarGiftDocument>.Filter.Ne(d => d.Converted, true) &
                                                        Builders<SavedStarGiftDocument>.Filter.Ne(d => d.IsUnique, true));
        if (claimed == null)
        {
            if (charged > 0) await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, charged);
            RpcErrors.RpcErrors400.StargiftAlreadyUpgraded.ThrowRpcError();
        }

        var oldMsgId = owner.IsChannel ? (int?)null : (gift.MessageId > 0 ? gift.MessageId : gift.LocalMsgId > 0 ? gift.LocalMsgId : null);
        var now = Now;
        var uniqueId = await UniqueStarGiftHelper.NextUniqueIdAsync(mongoDatabase);
        var num = gift.GiftNum is > 0 ? gift.GiftNum.Value : await UniqueStarGiftHelper.NextNumForGiftAsync(mongoDatabase, gift.GiftId);
        var baseTitle = type.Title ?? "Gift";
        var slug = $"{SlugPart(baseTitle)}-{num}";
        var theme = await GiftTypeThemeAsync(gift.GiftId);

        var unique = new UniqueStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            UniqueId = uniqueId,
            GiftId = gift.GiftId,
            Title = baseTitle,
            Slug = slug,
            Num = num,
            OwnerUserId = owner.UserId,
            OwnerChannelId = owner.ChannelId,
            FromUserId = gift.FromUserId,
            Date = gift.Date,
            AvailabilityIssued = num,
            AvailabilityTotal = type.AvailabilityTotal ?? Math.Max(num, type.AvailabilityTotal ?? 0),
            NameHidden = gift.NameHidden,
            OriginalDetailsDropped = !keepOriginalDetails,
            MessageText = keepOriginalDetails ? gift.MessageText : null,
            MessageEntities = keepOriginalDetails ? gift.MessageEntities : null,
            InitialSaleStars = gift.Stars > 0 ? gift.Stars : type.Stars,
            OriginalRecipientUserId = owner.UserId,
            Attributes = await UniqueStarGiftHelper.GenerateAttributesAsync(mongoDatabase, type),
            DocumentId = type.DocumentId,
            DocumentAccessHash = type.DocumentAccessHash,
            FileReference = type.FileReference,
            DocumentDate = type.DocumentDate,
            MimeType = type.MimeType,
            DocumentSize = type.DocumentSize,
            DcId = type.DcId,
            TransferStars = Math.Max(0, type.TransferStars),
            CraftChancePermille = UniqueStarGiftHelper.DefaultCraftChancePermille,
            OfferMinStars = (int)Math.Min(int.MaxValue, Math.Max(StarGiftLimits.GetResaleStarsMin(appConfigHelper), type.Stars)),
            ThemeAvailable = theme.ThemeAvailable,
            ThemeSettings = theme.ThemeSettings,
        };
        await Uniques.InsertOneAsync(unique);
        await Uniques.UpdateManyAsync(d => d.GiftId == gift.GiftId, Builders<UniqueStarGiftDocument>.Update.Max(d => d.AvailabilityIssued, num));

        var messageRandomId = Random.Shared.NextInt64(1, long.MaxValue);
        var upgraded = new SavedStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerUserId = owner.UserId,
            OwnerChannelId = owner.ChannelId,
            GiftId = gift.GiftId,
            Stars = gift.Stars,
            Saved = gift.Saved,
            PinnedToTop = gift.PinnedToTop,
            PinnedOrder = gift.PinnedToTop ? gift.PinnedOrder : 0,
            Date = now,
            RandomId = uniqueId,
            MessageRandomId = messageRandomId,
            IsUnique = true,
            UniqueSlug = slug,
            IsAuction = gift.IsAuction,
            GiftNum = gift.GiftNum,
            UpgradedFromMessageId = gift.MessageId,
            UpgradedFromSenderMessageId = gift.SenderMessageId,
            UpgradedFromSenderOwnerId = gift.SenderMessageOwnerId,
            DocumentId = type.DocumentId,
            DocumentAccessHash = type.DocumentAccessHash,
            FileReference = type.FileReference,
            DocumentDate = type.DocumentDate,
            MimeType = type.MimeType,
            DocumentSize = type.DocumentSize,
            DcId = type.DcId,
        };
        await Saved.InsertOneAsync(upgraded);
        await ReplaceCollectionReferencesAsync(owner, gift, oldMsgId, new StarGiftCollectionItem { Slug = slug });

        if (charged > 0)
        {
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -charged, gift: true,
                title: baseTitle, stargiftUpgrade: true, stargiftSlug: slug);
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        }

        logger.LogInformation("Star gift {GiftId} upgraded to {Slug} by {UserId} (prepaid={Prepaid}, keepDetails={Keep})",
            gift.GiftId, slug, input.UserId, gift.PrepaidUpgrade, keepOriginalDetails);

        if (owner.IsChannel)
        {
            return EmptyUpdates();
        }

        // The upgrade notice lives in the chat the gift came from (Saved Messages for own or system gifts).
        var counterpart = gift.FromUserId > 0 && gift.FromUserId != owner.UserId && !PeerKindHelper.IsSystemUserId(gift.FromUserId)
            ? gift.FromUserId
            : owner.UserId;
        await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(mongoDatabase, [unique]);
        var action = new TMessageActionStarGiftUnique
        {
            Upgrade = true,
            Saved = upgraded.Saved,
            PrepaidUpgrade = gift.PrepaidUpgrade,
            Gift = UniqueStarGiftHelper.ToTl(unique),
            TransferStars = unique.TransferStars,
            CanCraftAt = UniqueStarGiftHelper.CanCraftAt(unique),
            DropOriginalDetailsStars = keepOriginalDetails ? type.DropOriginalDetailsStars ?? StarGiftLimits.DefaultDropOriginalDetailsStars : null,
        };
        await SendFromCallerAsync(input, viaPaymentForm, counterpart, messageRandomId, action);
        return null;
    }

    // -------------------------------------------------------- prepaid upgrade

    private async Task<(SavedStarGiftDocument Gift, StarGiftDocument Type)> ResolvePrepaidTargetAsync(IRequestInput input, IInputPeer peer, string hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var target = peerHelper.GetPeer(peer, input.UserId);
        var f = Builders<SavedStarGiftDocument>.Filter;
        var ownerFilter = target.PeerType == PeerType.Channel
            ? f.Eq(d => d.OwnerChannelId, target.PeerId)
            : f.Eq(d => d.OwnerUserId, target.PeerType == PeerType.Self ? input.UserId : target.PeerId) & f.Eq(d => d.OwnerChannelId, 0L);
        var gift = await Saved.Find(ownerFilter & f.Eq(d => d.PrepaidUpgradeHash, hash) & f.Eq(d => d.IsUnique, false)).FirstOrDefaultAsync();
        if (gift == null || gift.Converted)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        if (gift!.PrepaidUpgrade)
        {
            RpcErrors.RpcErrors400.StargiftAlreadyUpgraded.ThrowRpcError();
        }

        var type = await Types.Find(d => d.GiftId == gift.GiftId).FirstOrDefaultAsync();
        if (type?.UpgradeStars is not > 0)
        {
            RpcErrors.RpcErrors400.StargiftUpgradeUnavailable.ThrowRpcError();
        }

        return (gift, type!);
    }

    public async Task<long> PrepaidUpgradePriceAsync(IRequestInput input, IInputPeer peer, string hash) =>
        (await ResolvePrepaidTargetAsync(input, peer, hash)).Type.UpgradeStars!.Value;

    public async Task<IUpdates?> PrepayUpgradeAsync(IRequestInput input, IInputPeer peer, string hash)
    {
        var (gift, type) = await ResolvePrepaidTargetAsync(input, peer, hash);
        var price = type.UpgradeStars!.Value;
        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, price))
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        var separate = gift.FromUserId != input.UserId;
        var updated = await Saved.FindOneAndUpdateAsync(
            Builders<SavedStarGiftDocument>.Filter.Eq(d => d.Id, gift.Id) &
            Builders<SavedStarGiftDocument>.Filter.Ne(d => d.Converted, true) &
            Builders<SavedStarGiftDocument>.Filter.Ne(d => d.PrepaidUpgrade, true),
            Builders<SavedStarGiftDocument>.Update
                .Set(d => d.PrepaidUpgrade, true)
                .Set(d => d.UpgradeSeparate, separate)
                .Set(d => d.UpgradeStars, price)
                .Set(d => d.PrepaidUpgradeHash, null));
        if (updated == null)
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, price);
            RpcErrors.RpcErrors400.StargiftAlreadyUpgraded.ThrowRpcError();
        }

        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -price, gift: true, title: type.Title,
            stargiftPrepaidUpgrade: true,
            peerUserId: gift.OwnerChannelId > 0 ? null : gift.OwnerUserId,
            peerChannelId: gift.OwnerChannelId > 0 ? gift.OwnerChannelId : null);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);

        // The original gift message now announces a paid upgrade.
        await messages.UpdateActionAsync(gift, action =>
        {
            if (action is not TMessageActionStarGift a) return null;
            a.UpgradeStars = price;
            a.UpgradeSeparate = separate;
            a.PrepaidUpgradeHash = null;
            return a;
        });

        if (gift.OwnerChannelId > 0 || gift.OwnerUserId == input.UserId || !separate)
        {
            return EmptyUpdates();
        }

        // Someone other than the sender paid: they get their own notice in the chat with the owner,
        // pointing at the gift message (gift_msg_id is meaningful only to the owner).
        var action = new TMessageActionStarGift
        {
            Gift = StarGiftTlBuilder.FromGift(type),
            PrepaidUpgrade = true,
            UpgradeSeparate = true,
            UpgradeStars = price,
            FromId = new TPeerUser { UserId = input.UserId },
            GiftMsgId = gift.MessageId > 0 ? gift.MessageId : null,
        };
        await SendFromCallerAsync(input, true, gift.OwnerUserId, Random.Shared.NextInt64(1, long.MaxValue), action);
        return null;
    }

    // ------------------------------------------------- drop original details

    private async Task<(SavedStarGiftDocument Gift, UniqueStarGiftDocument Unique, long Price)> ResolveDropAsync(IRequestInput input, IInputSavedStarGift inputGift)
    {
        var (gift, _) = await access.ResolveSavedAsync(input, inputGift);
        if (!gift.IsUnique || gift.UniqueSlug == null)
        {
            StarGiftErrors.NotUnique();
        }

        var unique = await Uniques.Find(d => d.Slug == gift.UniqueSlug).FirstOrDefaultAsync();
        if (unique == null || unique.Burned || unique.OriginalDetailsDropped || unique.NftJob != null)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var type = await Types.Find(d => d.GiftId == gift.GiftId).FirstOrDefaultAsync();
        return (gift, unique!, type?.DropOriginalDetailsStars ?? StarGiftLimits.DefaultDropOriginalDetailsStars);
    }

    public async Task<long> DropOriginalDetailsPriceAsync(IRequestInput input, IInputSavedStarGift inputGift) =>
        (await ResolveDropAsync(input, inputGift)).Price;

    public async Task<IUpdates> DropOriginalDetailsAsync(IRequestInput input, IInputSavedStarGift inputGift)
    {
        var (_, unique, price) = await ResolveDropAsync(input, inputGift);
        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, price))
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        // Once a withdrawal is reserved its public snapshot may already be in flight.
        var dropped = await Uniques.UpdateOneAsync(d => d.Id == unique.Id && !d.Burned &&
            d.OriginalDetailsDropped != true && d.NftJob == null && d.OwnerUserId == unique.OwnerUserId &&
            d.OwnerChannelId == unique.OwnerChannelId, Builders<UniqueStarGiftDocument>.Update
            .Set(d => d.OriginalDetailsDropped, true)
            .Set(d => d.MessageText, null)
            .Set(d => d.MessageEntities, null));
        if (dropped.ModifiedCount != 1)
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, price);
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }
        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -price, gift: true,
            title: unique.Title, stargiftDropOriginalDetails: true, stargiftSlug: unique.Slug);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        return EmptyUpdates();
    }

    // ---------------------------------------------------------------- transfer

    private async Task<(SavedStarGiftDocument Gift, StarGiftOwner Owner, UniqueStarGiftDocument Unique)> ResolveTransferAsync(
        IRequestInput input, IInputSavedStarGift inputGift)
    {
        var (gift, owner) = await access.ResolveSavedAsync(input, inputGift);
        if (!gift.IsUnique || gift.UniqueSlug == null)
        {
            StarGiftErrors.NotUnique();
        }

        var unique = await Uniques.Find(d => d.Slug == gift.UniqueSlug).FirstOrDefaultAsync();
        if (unique == null || unique.Burned)
        {
            StarGiftErrors.NotFound();
        }

        if (unique!.OwnerUserId != owner.UserId || unique.OwnerChannelId != owner.ChannelId)
        {
            StarGiftErrors.NotOwner();
        }

        unique.EnsureMovable();
        return (gift, owner, unique);
    }

    public async Task<long> TransferPriceAsync(IRequestInput input, IInputSavedStarGift inputGift) =>
        (await ResolveTransferAsync(input, inputGift)).Unique.TransferStars;

    public async Task<IUpdates?> TransferAsync(IRequestInput input, IInputSavedStarGift inputGift, IInputPeer toPeer, bool viaPaymentForm, long? quotedFee = null)
    {
        var (gift, owner, unique) = await ResolveTransferAsync(input, inputGift);
        var recipient = await ResolveCollectibleRecipientAsync(input, toPeer);
        if ((recipient.PeerType == PeerType.User && recipient.PeerId == owner.UserId && !owner.IsChannel) ||
            (recipient.PeerType == PeerType.Channel && recipient.PeerId == owner.ChannelId))
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var fee = unique.TransferStars;
        if (viaPaymentForm && fee != quotedFee) RpcErrors.RpcErrors406.StarsFormAmountMismatch.ThrowRpcError();
        if (fee > 0)
        {
            if (!viaPaymentForm) RpcErrors.RpcErrors400.PaymentRequired.ThrowRpcError();
            await StarsBalanceHelper.DebitOrThrowAsync(mongoDatabase, input.UserId, fee);
        }

        long randomId;
        try
        {
            randomId = await MoveCollectibleAsync(unique, gift, owner, recipient, input.UserId, resaleStars: null);
        }
        catch
        {
            if (fee > 0) await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, fee);
            throw;
        }

        if (fee > 0)
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -fee, gift: true,
                title: unique.Title, stargiftSlug: unique.Slug, peerUserId: unique.OwnerUserId > 0 ? unique.OwnerUserId : null,
                peerChannelId: unique.OwnerChannelId > 0 ? unique.OwnerChannelId : null);

        await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(mongoDatabase, [unique]);
        var action = new TMessageActionStarGiftUnique
        {
            Transferred = true,
            Saved = true,
            Gift = UniqueStarGiftHelper.ToTl(unique),
            FromId = owner.IsChannel ? new TPeerChannel { ChannelId = owner.ChannelId } : new TPeerUser { UserId = input.UserId },
            TransferStars = unique.TransferStars,
            CanCraftAt = UniqueStarGiftHelper.CanCraftAt(unique),
        };

        if (recipient.PeerType == PeerType.Channel)
        {
            action.Peer = new TPeerChannel { ChannelId = recipient.PeerId };
            action.SavedId = unique.UniqueId;
            await NotifyChannelAdminsAsync(recipient.PeerId, action);
            return EmptyUpdates();
        }

        await SendFromCallerAsync(input, viaPaymentForm, recipient.PeerId, randomId, action);
        return null;
    }

    private async Task<Peer> ResolveCollectibleRecipientAsync(IRequestInput input, IInputPeer toPeer, bool hasMessage = false)
    {
        var recipient = peerHelper.GetPeer(toPeer, input.UserId);
        if (recipient.PeerType == PeerType.Self) recipient = new Peer(PeerType.User, input.UserId);

        if (recipient.PeerType == PeerType.User)
        {
            var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(recipient.PeerId));
            if (user == null || user.Bot || PeerKindHelper.IsSystemUserId(recipient.PeerId))
            {
                RpcErrors.RpcErrors400.ToIdInvalid.ThrowRpcError();
            }

            if (recipient.PeerId != input.UserId)
            {
                var gps = await queryProcessor.ProcessAsync(new GetGlobalPrivacySettingsQuery(recipient.PeerId));
                if (hasMessage && gps?.NoncontactPeersPaidStars > 0)
                    StarGiftErrors.Throw("STARGIFT_MESSAGE_NOT_ALLOWED");
                if (gps?.DisallowUniqueStargifts == true)
                {
                    RpcErrors.RpcErrors403.UserPrivacyRestricted.ThrowRpcError();
                }
            }

            return recipient;
        }

        if (recipient.PeerType == PeerType.Channel)
        {
            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(recipient.PeerId));
            if (channel is { Broadcast: true })
            {
                return recipient;
            }
        }

        RpcErrors.RpcErrors400.ToIdInvalid.ThrowRpcError();
        return recipient;
    }

    /// <summary>
    /// Moves a collectible to a new owner: ownership, stored gift, collections and pins of the previous
    /// owner. Returns the random_id the delivering message must use.
    /// </summary>
    private async Task<long> MoveCollectibleAsync(UniqueStarGiftDocument unique, SavedStarGiftDocument? oldGift, StarGiftOwner oldOwner,
        Peer recipient, long fromUserId, long? resaleStars, bool listed = false,
        bool nameHidden = false, TTextWithEntities? message = null)
    {
        var newUserId = recipient.PeerType == PeerType.User ? recipient.PeerId : 0;
        var newChannelId = recipient.PeerType == PeerType.Channel ? recipient.PeerId : 0;
        var now = Now;

        var filter = Builders<UniqueStarGiftDocument>.Filter.Where(d => d.Id == unique.Id &&
            d.OwnerUserId == unique.OwnerUserId && d.OwnerChannelId == unique.OwnerChannelId && !d.Burned &&
            d.NftJob == null && d.NftOwnerAddress == null &&
            (d.IncidentHoldUntil == null || d.IncidentHoldUntil <= now));
        if (listed)
        {
            filter &= resaleStars.HasValue
                ? Builders<UniqueStarGiftDocument>.Filter.Where(d => d.ResellStars == unique.ResellStars && !d.ResaleTonOnly)
                : Builders<UniqueStarGiftDocument>.Filter.Eq(d => d.ResellTon, unique.ResellTon);
        }
        var moved = await Uniques.UpdateOneAsync(filter,
            Builders<UniqueStarGiftDocument>.Update
                .Set(d => d.OwnerUserId, newUserId)
                .Set(d => d.OwnerChannelId, newChannelId)
                .Set(d => d.ResellStars, 0L)
                .Set(d => d.ResellTon, 0L)
                .Set(d => d.ResaleTonOnly, false)
                .Set(d => d.Until, null)
                .Set(d => d.ThemePeerType, (int?)null)
                .Set(d => d.ThemePeerId, (long?)null)
                .Set(d => d.ThemeOwnerUserId, (long?)null));
        if (moved.ModifiedCount == 0)
        {
            StarGiftErrors.NotOwner();
        }

        unique.OwnerUserId = newUserId;
        unique.OwnerChannelId = newChannelId;
        unique.ResellStars = 0;
        unique.ResellTon = 0;
        unique.ResaleTonOnly = false;
        unique.ThemePeerType = null;
        unique.ThemePeerId = null;
        unique.ThemeOwnerUserId = null;

        await chatThemeService.ClearGiftThemeForGiftAsync(unique.Slug);

        if (oldGift != null)
        {
            var oldMsgId = oldOwner.IsChannel ? (int?)null : (oldGift.MessageId > 0 ? oldGift.MessageId : oldGift.LocalMsgId);
            await ReplaceCollectionReferencesAsync(oldOwner, oldGift, oldMsgId, null);
        }

        await Saved.DeleteManyAsync(d => d.IsUnique && d.UniqueSlug == unique.Slug);

        var saved = recipient.PeerType != PeerType.User || await IsAutoSavedAsync(fromUserId, recipient.PeerId);
        var randomId = Random.Shared.NextInt64(1, long.MaxValue);
        await Saved.InsertOneAsync(new SavedStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerUserId = newUserId,
            OwnerChannelId = newChannelId,
            FromUserId = fromUserId,
            NameHidden = nameHidden,
            MessageText = message?.Text,
            MessageEntities = message?.Entities,
            GiftId = unique.GiftId,
            Stars = resaleStars ?? 0,
            IsUnique = true,
            UniqueSlug = unique.Slug,
            RandomId = unique.UniqueId,
            MessageRandomId = randomId,
            Saved = saved,
            Date = now,
            GiftNum = unique.Num,
            DocumentId = unique.DocumentId,
            DocumentAccessHash = unique.DocumentAccessHash,
            FileReference = unique.FileReference,
            DocumentDate = unique.DocumentDate,
            MimeType = unique.MimeType,
            DocumentSize = unique.DocumentSize,
            DcId = unique.DcId,
        });
        return randomId;
    }

    public async Task<long> MoveToBuyerAsync(UniqueStarGiftDocument unique, long buyerUserId, long priceStars)
    {
        var oldOwner = new StarGiftOwner(unique.OwnerUserId, unique.OwnerChannelId, true);
        var oldGift = await Saved.Find(d => d.IsUnique && d.UniqueSlug == unique.Slug).FirstOrDefaultAsync();
        return await MoveCollectibleAsync(unique, oldGift, oldOwner, new Peer(PeerType.User, buyerUserId), unique.OwnerUserId, priceStars);
    }

    // ------------------------------------------------------------------ resale

    public async Task<(UniqueStarGiftDocument Gift, long Price, bool Ton)> ResalePriceAsync(IRequestInput input, string slug, bool ton)
    {
        var unique = await Uniques.Find(d => d.Slug == slug).FirstOrDefaultAsync();
        if (unique == null)
        {
            RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
        }

        if (unique!.Burned)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        unique.EnsureMovable();
        var useTon = ton || unique.ResaleTonOnly;
        var price = useTon ? unique.ResellTon : unique.ResellStars;
        if (price <= 0)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        if (unique.OwnerUserId == input.UserId ||
            (unique.OwnerChannelId > 0 && await access.CanManageChannelAsync(input.UserId, unique.OwnerChannelId)))
        {
            StarGiftErrors.OwnerInvalid();
        }

        return (unique, price, useTon);
    }

    public async Task<IUpdates?> BuyResaleAsync(IRequestInput input, TInputInvoiceStarGiftResale invoice, long quotedPrice, bool quotedTon)
    {
        var slug = invoice.Slug;
        var (unique, price, useTon) = await ResalePriceAsync(input, slug, invoice.Ton);
        var message = invoice.Message as TTextWithEntities;
        if (string.IsNullOrEmpty(message?.Text)) message = null;
        if (message?.Text.Length > StarGiftLimits.GetMessageLengthMax(appConfigHelper))
            RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
        var recipient = await ResolveCollectibleRecipientAsync(input, invoice.ToId, message != null);
        var nameHidden = input.Layer >= 229 && !invoice.ShowName;
        if (price != quotedPrice || useTon != quotedTon) RpcErrors.RpcErrors406.StarsFormAmountMismatch.ThrowRpcError();
        var sellerUserId = unique.OwnerUserId;
        var sellerChannelId = unique.OwnerChannelId;
        var oldOwner = new StarGiftOwner(sellerUserId, sellerChannelId, true);
        var oldGift = await Saved.Find(d => d.IsUnique && d.UniqueSlug == slug).FirstOrDefaultAsync();

        var debited = useTon
            ? await TonBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, price)
            : await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, price);
        if (!debited)
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        long randomId;
        try
        {
            randomId = await MoveCollectibleAsync(unique, oldGift, oldOwner, recipient, input.UserId, useTon ? null : price,
                listed: true, nameHidden: nameHidden, message: message);
        }
        catch
        {
            if (useTon) await TonBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, price);
            else await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, price);
            throw;
        }

        await Uniques.UpdateOneAsync(d => d.Id == unique.Id, useTon
            ? Builders<UniqueStarGiftDocument>.Update.Set(d => d.LastResaleTon, price)
            : Builders<UniqueStarGiftDocument>.Update.Set(d => d.LastResaleStars, price));
        if (!useTon) unique.LastResaleStars = price;

        var sellerShare = StarGiftLimits.SellerShare(price, useTon, appConfigHelper);
        var title = $"{unique.Title} #{unique.Num}";
        if (useTon)
        {
            await TonBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -price, gift: true, title: title);
            if (sellerUserId > 0)
            {
                await TonBalanceHelper.AddBalanceAsync(mongoDatabase, sellerUserId, sellerShare);
                await TonBalanceHelper.AddTransactionAsync(mongoDatabase, sellerUserId, sellerShare, gift: true, title: title);
            }
            else
            {
                await ChannelRevenueHelper.CreditAsync(mongoDatabase, sellerChannelId, ChannelRevenueHelper.TonCurrency, sellerShare,
                    sourceUserId: input.UserId, title: title);
            }
        }
        else
        {
            var transactionId = await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -price, gift: true, stargiftResale: true,
                title: title, stargiftSlug: slug,
                peerUserId: sellerUserId > 0 ? sellerUserId : null, peerChannelId: sellerChannelId > 0 ? sellerChannelId : null);
            if (sellerUserId > 0)
            {
                await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, sellerUserId, sellerShare);
                await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, sellerUserId, sellerShare, gift: true, stargiftResale: true,
                    title: title, stargiftSlug: slug, peerUserId: input.UserId, transactionId: transactionId);
            }
            else
            {
                await ChannelRevenueHelper.CreditAsync(mongoDatabase, sellerChannelId, ChannelRevenueHelper.StarsCurrency, sellerShare,
                    sourceUserId: input.UserId, title: title);
            }
        }

        if (useTon) await BalancePushHelper.PushTonBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        else await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        if (sellerUserId > 0)
        {
            if (useTon) await BalancePushHelper.PushTonBalanceAsync(objectMessageSender, mongoDatabase, sellerUserId);
            else await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, sellerUserId);
        }
        else if (sellerChannelId > 0)
        {
            await BalancePushHelper.PushChannelRevenueStatusByLookupAsync(
                objectMessageSender,
                mongoDatabase,
                sellerChannelId,
                useTon ? ChannelRevenueHelper.TonCurrency : ChannelRevenueHelper.StarsCurrency);
        }

        IStarsAmount Amount(long amount) => useTon ? new TStarsTonAmount { Amount = amount } : new TStarsAmount { Amount = amount, Nanos = 0 };
        await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(mongoDatabase, [unique]);
        var giftTl = UniqueStarGiftHelper.ToTl(unique);

        // The seller learns about the sale from the service notifications chat.
        if (sellerUserId > 0)
        {
            await messageAppService.SendMessageAsync([new SendMessageInput(
                SystemRequestInfo(),
                MyTelegramConsts.NotificationServiceUserId,
                new Peer(PeerType.User, sellerUserId),
                string.Empty,
                Random.Shared.NextInt64(1, long.MaxValue),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: new TMessageActionStarGiftUnique
                {
                    Gift = giftTl,
                    Transferred = true,
                    FromId = new TPeerUser { UserId = input.UserId },
                    Peer = recipient.PeerType == PeerType.Channel
                        ? new TPeerChannel { ChannelId = recipient.PeerId }
                        : new TPeerUser { UserId = recipient.PeerId },
                    SavedId = unique.UniqueId,
                    ResaleAmount = Amount(sellerShare),
                })]);
        }

        var buyerAction = new TMessageActionStarGiftUnique
        {
            NameHidden = nameHidden,
            Message = message,
            Gift = giftTl,
            Transferred = true,
            Saved = true,
            FromId = sellerChannelId > 0 ? new TPeerChannel { ChannelId = sellerChannelId } : new TPeerUser { UserId = sellerUserId },
            ResaleAmount = Amount(price),
            TransferStars = unique.TransferStars,
            CanCraftAt = UniqueStarGiftHelper.CanCraftAt(unique),
        };

        if (recipient.PeerType == PeerType.Channel)
        {
            buyerAction.Peer = new TPeerChannel { ChannelId = recipient.PeerId };
            buyerAction.SavedId = unique.UniqueId;
            await NotifyChannelAdminsAsync(recipient.PeerId, buyerAction);
            return EmptyUpdates();
        }

        // Bought for oneself it lands in Saved Messages; bought for someone else, in the chat with them.
        await SendFromCallerAsync(input, true, recipient.PeerId, randomId, buyerAction);
        return null;
    }

    // ------------------------------------------------------------------ crafting

    public Task<IUpdates?> CraftAsync(IRequestInput input, IList<IInputSavedStarGift> inputGifts) =>
        CraftAsync(input, inputGifts, Random.Shared.Next(1000));

    internal async Task<IUpdates?> CraftAsync(IRequestInput input, IList<IInputSavedStarGift> inputGifts, int roll)
    {
        if (inputGifts.Count is < 1 or > 4)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var now = Now;
        var parts = new List<(SavedStarGiftDocument Gift, UniqueStarGiftDocument Unique)>();
        foreach (var inputGift in inputGifts)
        {
            var (gift, owner) = await access.ResolveSavedAsync(input, inputGift);
            if (owner.IsChannel || !gift.IsUnique || gift.UniqueSlug == null)
            {
                StarGiftErrors.Throw("STARGIFT_CRAFT_UNAVAILABLE");
            }

            var unique = await Uniques.Find(d => d.Slug == gift.UniqueSlug).FirstOrDefaultAsync();
            if (unique == null || unique.Burned || unique.OwnerUserId != input.UserId)
            {
                StarGiftErrors.Throw("STARGIFT_CRAFT_UNAVAILABLE");
            }

            if (unique!.IncidentHoldUntil > Now) StarGiftErrors.Throw("STARGIFT_CRAFT_UNAVAILABLE");
            if (unique.Crafted)
            {
                StarGiftErrors.Throw("STARGIFT_ALREADY_CRAFTED");
            }

            if (!UniqueStarGiftHelper.CanCraftAt(unique).HasValue || unique.GiftId != gift.GiftId)
                StarGiftErrors.Throw("STARGIFT_CRAFT_UNAVAILABLE");

            if (parts.Any(p => p.Unique.Id == unique.Id))
            {
                RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
            }

            parts.Add((gift, unique));
        }

        if (parts.Any(p => p.Unique.GiftId != parts[0].Unique.GiftId) ||
            ((parts[0].Unique.WasOnBlockchain || parts[0].Unique.IsFromBlockchain) &&
             !(appConfigHelper?.GetBoolValue("stargifts_craft_minted_first_source", false) ?? false)))
        {
            StarGiftErrors.Throw("STARGIFT_CRAFT_UNAVAILABLE");
        }

        var type = await Types.Find(d => d.GiftId == parts[0].Unique.GiftId).FirstOrDefaultAsync();
        if (type == null)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        // The success rate is the sum of the inputs' craft_chance_permille.
        var chance = Math.Min(1000, parts.Sum(p => UniqueStarGiftHelper.CraftChance(p.Unique)));
        var succeeded = roll < chance;
        var owner0 = new StarGiftOwner(input.UserId, 0, true);

        // Validate the configured reward before consuming any source, even for a losing roll.
        var attributes = await UniqueStarGiftHelper.GenerateAttributesAsync(mongoDatabase, type!, true,
            parts.Select(p => p.Unique).ToArray(), appConfigHelper);
        var claimed = new List<ObjectId>();
        try
        {
            foreach (var (_, unique) in parts.OrderBy(p => p.Unique.Id))
            {
                var result = await Uniques.UpdateOneAsync(d => d.Id == unique.Id && !d.Burned && !d.Crafted &&
                    d.NftJob == null && d.NftOwnerAddress == null &&
                    (d.IncidentHoldUntil == null || d.IncidentHoldUntil <= now) &&
                    d.OwnerUserId == input.UserId && d.OwnerChannelId == 0, Builders<UniqueStarGiftDocument>.Update.Set(d => d.Burned, true));
                if (result.ModifiedCount != 1) StarGiftErrors.Throw("STARGIFT_CRAFT_UNAVAILABLE");
                claimed.Add(unique.Id);
            }
        }
        catch
        {
            if (claimed.Count != 0) await Uniques.UpdateManyAsync(d => claimed.Contains(d.Id),
                Builders<UniqueStarGiftDocument>.Update.Set(d => d.Burned, false));
            throw;
        }

        // Every input burns, whatever the outcome.
        foreach (var (gift, unique) in parts)
        {
            await Uniques.UpdateOneAsync(d => d.Id == unique.Id, Builders<UniqueStarGiftDocument>.Update
                .Set(d => d.ResaleTonOnly, false)
                .Set(d => d.ResellStars, 0L)
                .Set(d => d.ResellTon, 0L)
                .Set(d => d.Until, null)
                .Set(d => d.ThemePeerType, (int?)null)
                .Set(d => d.ThemePeerId, (long?)null)
                .Set(d => d.ThemeOwnerUserId, (long?)null));
            await chatThemeService.ClearGiftThemeForGiftAsync(unique.Slug);
            await ReplaceCollectionReferencesAsync(owner0, gift, gift.MessageId > 0 ? gift.MessageId : gift.LocalMsgId, null);
            await Saved.DeleteOneAsync(d => d.Id == gift.Id);
        }

        await Types.UpdateOneAsync(d => d.GiftId == type!.GiftId && d.AvailabilityTotal != null,
            Builders<StarGiftDocument>.Update.Inc(d => d.AvailabilityTotal, -(parts.Count - (succeeded ? 1 : 0))));

        logger.LogInformation("Craft by {UserId}: {Count} x gift {GiftId}, chance {Chance}‰, success={Success}",
            input.UserId, parts.Count, type!.GiftId, chance, succeeded);

        if (!succeeded)
        {
            return EmptyUpdates(new TUpdateStarGiftCraftFail());
        }

        // The first gift's identity (id, slug, number) is reused for the crafted collectible.
        var first = parts[0].Unique;
        first.Attributes = attributes;
        first.ResaleTonOnly = false;
        first.Until = null;
        first.Burned = false;
        first.Crafted = true;
        first.Date = now;
        first.TransferLockedUntil = null;
        first.InitialSaleStars = parts.Sum(p => p.Unique.InitialSaleStars);
        first.CraftChancePermille = null;
        first.ResellStars = 0;
        first.ResellTon = 0;
        first.ThemePeerType = null;
        first.ThemePeerId = null;
        first.ThemeOwnerUserId = null;
        await Uniques.ReplaceOneAsync(d => d.Id == first.Id, first);

        var randomId = Random.Shared.NextInt64(1, long.MaxValue);
        await Saved.InsertOneAsync(new SavedStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerUserId = input.UserId,
            FromUserId = input.UserId,
            GiftId = first.GiftId,
            Stars = first.InitialSaleStars,
            IsUnique = true,
            UniqueSlug = first.Slug,
            RandomId = first.UniqueId,
            MessageRandomId = randomId,
            Saved = true,
            Date = now,
            GiftNum = first.Num,
            DocumentId = first.DocumentId,
            DocumentAccessHash = first.DocumentAccessHash,
            FileReference = first.FileReference,
            DocumentDate = first.DocumentDate,
            MimeType = first.MimeType,
            DocumentSize = first.DocumentSize,
            DcId = first.DcId,
        });

        await SendFromCallerAsync(input, false, input.UserId, randomId, new TMessageActionStarGiftUnique
        {
            Craft = true,
            Saved = true,
            Gift = UniqueStarGiftHelper.ToTl(first),
            TransferStars = first.TransferStars,
        });
        return null;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Sends a gift service message from the caller. The request's msg_id is kept, so the RPC result
    /// is produced by the message saga and contains the created message.
    /// </summary>
    private async Task SendFromCallerAsync(IRequestInput input, bool asPaymentResult, long toUserId, long randomId, IMessageAction action)
    {
        if (asPaymentResult)
        {
            await messages.ExpectPaymentResultAsync(input);
        }

        await messageAppService.SendMessageAsync([new SendMessageInput(
            input.ToRequestInfo(),
            input.UserId,
            new Peer(PeerType.User, toUserId),
            string.Empty,
            randomId,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action)]);
    }

    private async Task NotifyChannelAdminsAsync(long channelId, IMessageAction action)
    {
        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(channelId));
        if (channel == null) return;
        var adminIds = channel.AdminList.Where(a => a.AdminRights.PostMessages).Select(a => a.UserId)
            .Append(channel.CreatorId).Where(id => id > 0).Distinct();
        foreach (var adminId in adminIds)
        {
            await messageAppService.SendMessageAsync([new SendMessageInput(
                SystemRequestInfo(),
                MyTelegramConsts.NotificationServiceUserId,
                new Peer(PeerType.User, adminId),
                string.Empty,
                Random.Shared.NextInt64(1, long.MaxValue),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: action)]);
        }
    }

    private static RequestInfo SystemRequestInfo() => RequestInfo.Empty with
    {
        UserId = MyTelegramConsts.NotificationServiceUserId,
        Layer = MyTelegramConsts.Layer,
        Date = DateTime.UtcNow.ToTimestamp(),
        RequestId = Guid.NewGuid()
    };

    private async Task<bool> IsAutoSavedAsync(long senderUserId, long recipientUserId)
    {
        if (recipientUserId == senderUserId) return true;
        var autoSave = true;
        await privacyAppService.ApplyPrivacyAsync(senderUserId, recipientUserId, _ => autoSave = false, [PrivacyType.StarGiftsAutoSave]);
        return autoSave;
    }

    /// <summary>
    /// Rewrites (or removes, when <paramref name="replacement"/> is null) the owner's collection entries
    /// pointing at a gift whose identity changed.
    /// </summary>
    private async Task ReplaceCollectionReferencesAsync(StarGiftOwner owner, SavedStarGiftDocument gift, int? msgId, StarGiftCollectionItem? replacement)
    {
        var col = mongoDatabase.GetCollection<StarGiftCollectionDocument>("star-gift-collections");
        var docs = await col.Find(owner.CollectionFilter).ToListAsync();
        foreach (var doc in docs)
        {
            var index = doc.Items.FindIndex(i => StarGiftCollectionHelper.Matches(i, gift, msgId));
            if (index < 0) continue;
            if (replacement == null) doc.Items.RemoveAt(index);
            else doc.Items[index] = replacement;
            await col.ReplaceOneAsync(d => d.Id == doc.Id, doc);
        }
    }

    private static string SlugPart(string title)
    {
        var chars = title.Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-').ToArray();
        var slug = new string(chars).Trim().Replace(' ', '-');
        return string.IsNullOrEmpty(slug) ? "Gift" : slug;
    }

    private async Task<(bool ThemeAvailable, UniqueGiftThemeSettings[]? ThemeSettings)> GiftTypeThemeAsync(long giftId)
    {
        var doc = await mongoDatabase.GetCollection<BsonDocument>("star-gifts")
            .Find(Builders<BsonDocument>.Filter.Eq("GiftId", giftId)).FirstOrDefaultAsync();
        if (doc == null || !doc.Contains("ThemeAvailable") || !doc["ThemeAvailable"].ToBoolean()) return (false, null);
        var typeDoc = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<StarGiftThemeCarrier>(doc);
        return (true, typeDoc.ThemeSettings);
    }

    [MongoDB.Bson.Serialization.Attributes.BsonIgnoreExtraElements]
    private sealed class StarGiftThemeCarrier
    {
        public ObjectId Id { get; set; }
        public UniqueGiftThemeSettings[]? ThemeSettings { get; set; }
    }
}
