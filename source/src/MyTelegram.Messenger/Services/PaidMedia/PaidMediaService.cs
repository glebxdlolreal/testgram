using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.PaidMedia;

public sealed record PreparedPaidMedia(
    TMessageMediaPaidMedia PreviewMedia,
    List<IMessageMedia> RevealedMedia,
    PaidMediaDocument Document);

/// <summary>
/// Single application service for the full Telegram Paid Media lifecycle:
/// creation/validation, scheduled editing, payment form issuance, atomic Stars checkout,
/// revenue routing (broadcast channel vs. bot wallet + affiliate split), bot purchase updates
/// and <c>messages.getExtendedMedia</c>.
/// See https://corefork.telegram.org/api/paid-media
/// </summary>
public interface IPaidMediaService
{
    Task<PreparedPaidMedia> PrepareForSendAsync(
        IRequestInput input,
        TInputMediaPaidMedia inputPaidMedia,
        Peer toPeer,
        IChannelReadModel? channelReadModel,
        long ownerPeerId,
        Func<Task<int>> allocateMessageIdAsync);

    Task<(TMessageMediaPaidMedia PreviewMedia, List<IMessageMedia> RevealedMedia)> PrepareForScheduledEditAsync(
        IRequestInput input,
        TInputMediaPaidMedia inputPaidMedia,
        PaidMediaDocument existingDocument);

    Task SaveDocumentAsync(PaidMediaDocument document);

    Task DeleteDocumentAsync(string id);

    Task UpdateDocumentMediaAsync(string id, long starsAmount, List<IMessageMedia> revealedMedia);

    Task<PaidMediaDocument?> CloneForRepeatAsync(long ownerPeerId, int sourceMessageId, int newMessageId);

    Task<bool> CanUserViewUnlockedAsync(PaidMediaDocument doc, long userId);

    Task<bool> CanHandleInvoiceAsync(IRequestInput input, TInputInvoiceMessage invoiceMessage);

    Task<IPaymentForm?> TryBuildPaymentFormAsync(IRequestInput input, TInputInvoiceMessage invoiceMessage);

    Task<IPaymentResult> PayAsync(
        IRequestInput input,
        long formId,
        TInputInvoiceMessage invoiceMessage,
        bool pushBuyerStarsBalance = false);

    Task<IUpdates> GetExtendedMediaAsync(IRequestInput input, IInputPeer inputPeer, IEnumerable<int>? messageIds);
}

public sealed class PaidMediaService(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IMediaHelper mediaHelper,
    IQueryProcessor queryProcessor,
    IAppConfigHelper appConfigHelper,
    IObjectMessageSender objectMessageSender,
    IUserConverterService userConverterService,
    IBotUpdatesSender botUpdatesSender,
    IAttachedStickerRecorder attachedStickerRecorder,
    IMessageMediaResponseService messageMediaResponseService,
    ILogger<PaidMediaService> logger) : IPaidMediaService, ITransientDependency
{
    public async Task<PreparedPaidMedia> PrepareForSendAsync(
        IRequestInput input,
        TInputMediaPaidMedia inputPaidMedia,
        Peer toPeer,
        IChannelReadModel? channelReadModel,
        long ownerPeerId,
        Func<Task<int>> allocateMessageIdAsync)
    {
        var senderUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        var businessBotId = BusinessConnectionScope.CurrentBotId ?? input.ToRequestInfo().BusinessBotId;
        var isBotSender = senderUser?.Bot == true || businessBotId.HasValue;
        var sellerUserId = businessBotId ?? input.UserId;
        var isBroadcastChannel = toPeer.PeerType == PeerType.Channel &&
                                 channelReadModel is { Broadcast: true, IsMonoforum: false };

        if (!isBotSender)
        {
            // Regular users may only post paid media to a broadcast channel where they have post_messages.
            // See https://corefork.telegram.org/api/paid-media and tdlib MessageContent.cpp.
            if (!isBroadcastChannel)
            {
                PaidMediaExtraRpcErrors.ExtendedMediaPeerInvalid.ThrowRpcError();
            }

            EnsureCanPostInBroadcastChannel(channelReadModel!, input.UserId);

            // inputMediaPaidMedia.payload is documented as Bots only.
            if (!string.IsNullOrEmpty(inputPaidMedia.Payload))
            {
                RpcErrors.RpcErrors400.ExtendedMediaInvalid.ThrowRpcError();
            }
        }
        else
        {
            if (toPeer.PeerType == PeerType.Self || (toPeer.PeerType == PeerType.User && toPeer.PeerId == input.UserId))
            {
                PaidMediaExtraRpcErrors.ExtendedMediaPeerInvalid.ThrowRpcError();
            }

            if (isBroadcastChannel)
            {
                EnsureCanPostInBroadcastChannel(channelReadModel!, input.UserId);
            }
        }

        ValidateAmountAndMediaList(inputPaidMedia, isBotSender);

        var (previewMedia, revealed) = await SaveAndBuildPreviewsAsync(inputPaidMedia, input.UserId);
        var messageId = await allocateMessageIdAsync();

        var doc = new PaidMediaDocument
        {
            Id = PaidMediaHelper.MakeId(ownerPeerId, messageId),
            OwnerPeerId = ownerPeerId,
            MsgId = messageId,
            ChannelId = toPeer.PeerType == PeerType.Channel ? toPeer.PeerId : 0,
            SellerUserId = sellerUserId,
            SenderUserId = input.UserId,
            StarsAmount = inputPaidMedia.StarsAmount,
            Payload = isBotSender && !isBroadcastChannel ? inputPaidMedia.Payload : null,
            ExtendedMedia = revealed.Select(x => x.ToBytes()).ToList(),
            BuyerUserIds = [],
            Date = DateTime.UtcNow.ToTimestamp(),
            ToPeerType = toPeer.PeerType,
            ToPeerId = toPeer.PeerId,
            IsBroadcastChannel = isBroadcastChannel
        };

        return new PreparedPaidMedia(previewMedia, revealed, doc);
    }

    public async Task<(TMessageMediaPaidMedia PreviewMedia, List<IMessageMedia> RevealedMedia)> PrepareForScheduledEditAsync(
        IRequestInput input,
        TInputMediaPaidMedia inputPaidMedia,
        PaidMediaDocument existingDocument)
    {
        var senderUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        var isBotSender = senderUser?.Bot == true;
        ValidateAmountAndMediaList(inputPaidMedia, isBotSender);
        return await SaveAndBuildPreviewsAsync(inputPaidMedia, input.UserId);
    }

    public async Task SaveDocumentAsync(PaidMediaDocument document)
    {
        await mongoDatabase.GetCollection<PaidMediaDocument>(PaidMediaHelper.CollectionName).ReplaceOneAsync(
            x => x.Id == document.Id,
            document,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task DeleteDocumentAsync(string id)
    {
        await mongoDatabase.GetCollection<PaidMediaDocument>(PaidMediaHelper.CollectionName)
            .DeleteOneAsync(x => x.Id == id);
    }

    public async Task UpdateDocumentMediaAsync(string id, long starsAmount, List<IMessageMedia> revealedMedia)
    {
        await mongoDatabase.GetCollection<PaidMediaDocument>(PaidMediaHelper.CollectionName).UpdateOneAsync(
            x => x.Id == id,
            Builders<PaidMediaDocument>.Update
                .Set(x => x.StarsAmount, starsAmount)
                .Set(x => x.ExtendedMedia, revealedMedia.Select(m => m.ToBytes()).ToList()));
    }

    public async Task<PaidMediaDocument?> CloneForRepeatAsync(long ownerPeerId, int sourceMessageId, int newMessageId)
    {
        var source = await PaidMediaHelper.FindAsync(mongoDatabase, ownerPeerId, sourceMessageId);
        if (source == null)
            return null;

        var clone = new PaidMediaDocument
        {
            Id = PaidMediaHelper.MakeId(ownerPeerId, newMessageId),
            OwnerPeerId = ownerPeerId,
            MsgId = newMessageId,
            ChannelId = source.ChannelId,
            SellerUserId = source.SellerUserId,
            SenderUserId = source.SenderUserId,
            StarsAmount = source.StarsAmount,
            Payload = source.Payload,
            ExtendedMedia = [.. source.ExtendedMedia],
            BuyerUserIds = [],
            Date = DateTime.UtcNow.ToTimestamp(),
            ToPeerType = source.ToPeerType,
            ToPeerId = source.ToPeerId,
            IsBroadcastChannel = source.IsBroadcastChannel
        };

        await SaveDocumentAsync(clone);
        return clone;
    }

    public async Task<bool> CanUserViewUnlockedAsync(PaidMediaDocument doc, long userId)
    {
        if (PaidMediaHelper.IsPurchasedBy(doc, userId))
            return true;

        if (userId <= 0 || !doc.IsChannelPost || doc.ChannelId <= 0)
            return false;

        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(doc.ChannelId));
        if (channel == null)
            return false;

        return channel.CreatorId == userId || channel.AdminList.Any(a => a.UserId == userId);
    }

    public async Task<bool> CanHandleInvoiceAsync(IRequestInput input, TInputInvoiceMessage invoiceMessage)
    {
        return await PaidMediaHelper.ResolveInvoiceAsync(mongoDatabase, peerHelper, input, invoiceMessage) != null;
    }

    public async Task<IPaymentForm?> TryBuildPaymentFormAsync(IRequestInput input, TInputInvoiceMessage invoiceMessage)
    {
        var context = await PaidMediaHelper.ResolveInvoiceAsync(mongoDatabase, peerHelper, input, invoiceMessage);
        if (context == null)
            return null;

        var doc = context.Document;
        if (await CanUserViewUnlockedAsync(doc, input.UserId))
        {
            RpcErrors.RpcErrors400.MediaAlreadyPaid.ThrowRpcError();
        }

        var formId = await PaidMediaPaymentForms.IssueAsync(mongoDatabase, input.UserId, doc.Id, doc.StarsAmount);
        var botId = doc.IsChannelPost
            ? MyTelegramConsts.NotificationServiceUserId
            : doc.EffectiveSellerUserId;

        var users = new TVector<IUser>();
        var sellerUser = await TryGetUserTlAsync(input, botId);
        if (sellerUser != null)
        {
            users.Add(sellerUser);
        }

        return new TPaymentFormStars
        {
            FormId = formId,
            BotId = botId,
            Title = "Paid media",
            Description = $"Unlock paid media for {doc.StarsAmount} Telegram Stars",
            Invoice = new TInvoice
            {
                Currency = BotInvoiceHelper.StarsCurrency,
                Prices = [new TLabeledPrice { Label = "Paid media", Amount = doc.StarsAmount }],
            },
            Users = users,
        };
    }

    public async Task<IPaymentResult> PayAsync(
        IRequestInput input,
        long formId,
        TInputInvoiceMessage invoiceMessage,
        bool pushBuyerStarsBalance = false)
    {
        var context = await PaidMediaHelper.ResolveInvoiceAsync(mongoDatabase, peerHelper, input, invoiceMessage);
        if (context == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var doc = context!.Document;
        if (await CanUserViewUnlockedAsync(doc, input.UserId))
        {
            RpcErrors.RpcErrors400.MediaAlreadyPaid.ThrowRpcError();
        }

        await PaidMediaPaymentForms.ConsumeAsync(mongoDatabase, input.UserId, formId, doc.Id, doc.StarsAmount);

        var claimed = await PaidMediaHelper.TryClaimPurchaseAsync(mongoDatabase, doc.Id, input.UserId);
        if (!claimed)
        {
            await PaidMediaPaymentForms.ReleaseAsync(mongoDatabase, formId);
            RpcErrors.RpcErrors400.MediaAlreadyPaid.ThrowRpcError();
        }

        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, doc.StarsAmount))
        {
            await PaidMediaHelper.ReleasePurchaseClaimAsync(mongoDatabase, doc.Id, input.UserId);
            await PaidMediaPaymentForms.ReleaseAsync(mongoDatabase, formId);
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        var txId = StarsBalanceHelper.NewTransactionId();
        var txMedia = PaidMediaHelper.ToTransactionExtendedMedia(doc.ExtendedMedia);

        if (doc.IsChannelPost)
        {
            // Channel paid media: revenue goes to the broadcast channel ledger even when posted by a bot admin.
            // Title MUST remain null so TDLib StarManager classifies the transaction as ChannelPaidMediaPurchase /
            // ChannelPaidMediaSale instead of falling into the product_info (bot invoice) branch.
            await StarsBalanceHelper.AddTransactionAsync(
                mongoDatabase,
                input.UserId,
                -doc.StarsAmount,
                peerChannelId: doc.ChannelId,
                title: null,
                msgId: doc.MsgId,
                extendedMedia: txMedia,
                transactionId: txId);

            await ChannelRevenueHelper.CreditAsync(
                mongoDatabase,
                doc.ChannelId,
                ChannelRevenueHelper.StarsCurrency,
                doc.StarsAmount,
                sourceUserId: input.UserId,
                title: null,
                msgId: doc.MsgId,
                extendedMedia: txMedia,
                transactionId: txId);

            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(doc.ChannelId));
            if (channel != null)
            {
                await BalancePushHelper.PushChannelRevenueStatusAsync(
                    objectMessageSender,
                    mongoDatabase,
                    doc.ChannelId,
                    PeerType.Channel,
                    channel.CreatorId,
                    ChannelRevenueHelper.StarsCurrency);
            }
        }
        else
        {
            // Non-channel bot paid media: proceeds go to the bot's own Stars wallet (minus any affiliate split).
            var sellerBotId = doc.EffectiveSellerUserId;
            var (commissionAmount, commissionPermille, affiliatePeerId, affiliatePeerType) =
                await ResolveAffiliateAsync(input.UserId, sellerBotId, doc.StarsAmount);
            var botAmount = doc.StarsAmount - commissionAmount;

            await StarsBalanceHelper.AddTransactionAsync(
                mongoDatabase,
                input.UserId,
                -doc.StarsAmount,
                peerUserId: sellerBotId,
                title: null,
                extendedMedia: txMedia,
                transactionId: txId);

            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, sellerBotId, botAmount);
            var payloadBytes = string.IsNullOrEmpty(doc.Payload) ? null : Encoding.UTF8.GetBytes(doc.Payload);
            await StarsBalanceHelper.AddTransactionAsync(
                mongoDatabase,
                sellerBotId,
                botAmount,
                peerUserId: input.UserId,
                title: null,
                extendedMedia: txMedia,
                transactionId: txId,
                botPayload: payloadBytes,
                starrefCommissionPermille: commissionAmount > 0 ? commissionPermille : null,
                starrefPeerUserId: commissionAmount > 0 && affiliatePeerType == PeerType.User ? affiliatePeerId : null,
                starrefPeerChannelId: commissionAmount > 0 && affiliatePeerType == PeerType.Channel ? affiliatePeerId : null,
                starrefAmount: commissionAmount > 0 ? commissionAmount : null);

            await CreditAffiliateIfAnyAsync(
                sellerBotId,
                commissionAmount,
                affiliatePeerId,
                affiliatePeerType);

            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, sellerBotId);

            // "A user purchased paid media with a non-empty payload sent by the bot in a non-channel chat"
            // Delivered through IBotUpdatesSender so qts uses IBotQtsCounter and persists for updates.getDifference.
            if (!string.IsNullOrEmpty(doc.Payload))
            {
                var sellerUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(sellerBotId));
                if (sellerUser?.Bot == true)
                {
                    var buyerTl = await TryGetUserTlAsync(input, input.UserId);
                    IList<IUser>? users = buyerTl != null ? [buyerTl] : null;
                    await botUpdatesSender.PushUpdateToBotAsync(
                        sellerBotId,
                        qts => new TUpdateBotPurchasedPaidMedia
                        {
                            UserId = input.UserId,
                            Payload = doc.Payload!,
                            Qts = qts
                        },
                        users: users);
                }
            }
        }

        if (pushBuyerStarsBalance)
        {
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        }

        var responseUpdates = BuildExtendedMediaUpdates(context, input.Layer);
        var pushUpdates = BuildExtendedMediaUpdates(context, layer: 0);

        // Push only to the buyer's OTHER online sessions; the calling session receives payments.paymentResult.
        await objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            pushUpdates,
            excludeAuthKeyId: input.PermAuthKeyId,
            pts: 0);

        logger.LogInformation(
            "Paid media purchased: id={PaidMediaId} buyer={BuyerUserId} stars={Stars} channelPost={IsChannelPost} txId={TxId}",
            doc.Id, input.UserId, doc.StarsAmount, doc.IsChannelPost, txId);

        return new TPaymentResult { Updates = responseUpdates };
    }

    public async Task<IUpdates> GetExtendedMediaAsync(IRequestInput input, IInputPeer inputPeer, IEnumerable<int>? messageIds)
    {
        var peer = peerHelper.GetPeer(inputPeer, input.UserId);
        if (peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (peer!.PeerType == PeerType.Channel)
        {
            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
            if (channel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }
        }

        var updates = new TVector<IUpdate>();
        if (messageIds != null)
        {
            foreach (var msgId in messageIds.Distinct())
            {
                if (msgId <= 0)
                    continue;

                var context = await PaidMediaHelper.ResolveMessageAsync(mongoDatabase, peer, input.UserId, msgId);
                if (context == null || !await CanUserViewUnlockedAsync(context.Document, input.UserId))
                    continue;

                updates.Add(new TUpdateMessageExtendedMedia
                {
                    Peer = context.DisplayPeer.ToPeer(),
                    MsgId = context.DisplayMsgId,
                    ExtendedMedia = ToLayeredRevealedExtendedMedia(context.Document.ExtendedMedia, input.Layer)
                });
            }
        }

        return new TUpdates
        {
            Updates = updates,
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };
    }

    private void ValidateAmountAndMediaList(TInputMediaPaidMedia inputPaidMedia, bool isBotSender)
    {
        var maxStars = Math.Max(
            1L,
            appConfigHelper.GetInt32Value("stars_paid_post_amount_max", (int)PaidMediaHelper.DefaultMaxStarsAmount));

        if (inputPaidMedia.StarsAmount <= 0 || inputPaidMedia.StarsAmount > maxStars)
        {
            RpcErrors.RpcErrors400.ExtendedMediaAmountInvalid.ThrowRpcError();
        }

        if (inputPaidMedia.ExtendedMedia == null || inputPaidMedia.ExtendedMedia.Count == 0)
        {
            PaidMediaExtraRpcErrors.ExtendedMediaEmpty.ThrowRpcError();
        }

        if (inputPaidMedia.ExtendedMedia!.Count > PaidMediaHelper.MaxExtendedMediaCount)
        {
            RpcErrors.RpcErrors400.ExtendedMediaInvalid.ThrowRpcError();
        }

        if (inputPaidMedia.ExtendedMedia.Any(x => !PaidMediaHelper.IsAllowedInputMedia(x)))
        {
            RpcErrors.RpcErrors400.ExtendedMediaInvalid.ThrowRpcError();
        }

        if (isBotSender && !string.IsNullOrEmpty(inputPaidMedia.Payload) &&
            Encoding.UTF8.GetByteCount(inputPaidMedia.Payload) > PaidMediaHelper.MaxPayloadBytes)
        {
            RpcErrors.RpcErrors400.InvoicePayloadInvalid.ThrowRpcError();
        }
    }

    private async Task<(TMessageMediaPaidMedia PreviewMedia, List<IMessageMedia> RevealedMedia)> SaveAndBuildPreviewsAsync(
        TInputMediaPaidMedia inputPaidMedia,
        long userId)
    {
        var revealed = new List<IMessageMedia>(inputPaidMedia.ExtendedMedia.Count);
        var previews = new TVector<IMessageExtendedMedia>();

        foreach (var item in inputPaidMedia.ExtendedMedia)
        {
            var strippedThumb = await PaidMediaHelper.TryCreatePreviewThumbFromUploadAsync(mongoDatabase, userId, item);
            var saved = await mediaHelper.SaveMediaAsync(item, userId);
            if (!PaidMediaHelper.IsAllowedSavedMedia(saved))
            {
                RpcErrors.RpcErrors400.ExtendedMediaInvalid.ThrowRpcError();
            }

            saved = await attachedStickerRecorder.ProcessAsync(item, saved) ?? saved!;
            strippedThumb ??= await PaidMediaHelper.TryCreatePreviewThumbFromStoredMediaAsync(mongoDatabase, saved!);
            revealed.Add(saved!);
            previews.Add(PaidMediaHelper.ToPreview(saved!, strippedThumb));
        }

        return (new TMessageMediaPaidMedia
        {
            StarsAmount = inputPaidMedia.StarsAmount,
            ExtendedMedia = previews
        }, revealed);
    }

    private static void EnsureCanPostInBroadcastChannel(IChannelReadModel channel, long userId)
    {
        if (channel.CreatorId == userId)
            return;

        var admin = channel.AdminList.FirstOrDefault(p => p.UserId == userId);
        if (admin == null || !admin.AdminRights.PostMessages)
        {
            RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
        }
    }

    private TUpdates BuildExtendedMediaUpdates(PaidMediaInvoiceContext context, int layer)
    {
        var doc = context.Document;
        var revealed = ToLayeredRevealedExtendedMedia(doc.ExtendedMedia, layer);
        var updateList = new TVector<IUpdate>
        {
            new TUpdateMessageExtendedMedia
            {
                Peer = context.DisplayPeer.ToPeer(),
                MsgId = context.DisplayMsgId,
                ExtendedMedia = revealed
            }
        };

        // When a buyer unlocks a forwarded copy of a channel paid post (e.g. from Saved Messages,
        // a private chat, or the linked discussion group), also emit the update for the canonical
        // channel message so clients immediately unlock both copies.
        if (doc.IsChannelPost && doc.ChannelId > 0 && doc.MsgId > 0 &&
            (context.DisplayPeer.PeerType != PeerType.Channel ||
             context.DisplayPeer.PeerId != doc.ChannelId ||
             context.DisplayMsgId != doc.MsgId))
        {
            updateList.Add(new TUpdateMessageExtendedMedia
            {
                Peer = new TPeerChannel { ChannelId = doc.ChannelId },
                MsgId = doc.MsgId,
                ExtendedMedia = ToLayeredRevealedExtendedMedia(doc.ExtendedMedia, layer)
            });
        }

        return new TUpdates
        {
            Updates = updateList,
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };
    }

    private TVector<IMessageExtendedMedia> ToLayeredRevealedExtendedMedia(IEnumerable<byte[]> mediaBytes, int layer)
    {
        var revealed = PaidMediaHelper.ToRevealedExtendedMedia(mediaBytes);
        if (layer <= 0)
            return revealed;

        var layered = new TVector<IMessageExtendedMedia>();
        foreach (var item in revealed)
        {
            if (item is TMessageExtendedMedia em)
            {
                layered.Add(new TMessageExtendedMedia
                {
                    Media = messageMediaResponseService.ToLayeredData(em.Media, layer) ?? em.Media
                });
            }
            else
            {
                layered.Add(item);
            }
        }

        return layered;
    }

    private async Task<IUser?> TryGetUserTlAsync(IRequestInput input, long userId)
    {
        if (userId <= 0)
            return null;

        try
        {
            var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(userId));
            return user == null ? null : userConverterService.ToUser(input, user, layer: input.Layer);
        }
        catch
        {
            return null;
        }
    }

    private async Task<(long Amount, int Permille, long PeerId, PeerType PeerType)> ResolveAffiliateAsync(
        long userId,
        long botId,
        long totalAmount)
    {
        var referral = await mongoDatabase.GetCollection<BsonDocument>("star_referrals")
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("user_id", userId),
                Builders<BsonDocument>.Filter.Eq("bot_id", botId),
                Builders<BsonDocument>.Filter.Eq("revoked", false)))
            .FirstOrDefaultAsync();

        if (referral == null)
        {
            return (0, 0, 0, PeerType.User);
        }

        var permille = referral["commission_permille"].AsInt32;
        var amount = totalAmount * permille / 1000;

        if (referral.Contains("peer_user_id") && !referral["peer_user_id"].IsBsonNull && referral["peer_user_id"].AsInt64 > 0)
        {
            return (amount, permille, referral["peer_user_id"].AsInt64, PeerType.User);
        }

        if (referral.Contains("peer_channel_id") && !referral["peer_channel_id"].IsBsonNull && referral["peer_channel_id"].AsInt64 > 0)
        {
            return (amount, permille, referral["peer_channel_id"].AsInt64, PeerType.Channel);
        }

        return (0, 0, 0, PeerType.User);
    }

    private async Task CreditAffiliateIfAnyAsync(
        long botId,
        long commissionAmount,
        long affiliatePeerId,
        PeerType affiliatePeerType)
    {
        if (commissionAmount <= 0 || affiliatePeerId <= 0)
            return;

        if (affiliatePeerType == PeerType.Channel)
        {
            await ChannelRevenueHelper.CreditAsync(
                mongoDatabase,
                affiliatePeerId,
                ChannelRevenueHelper.StarsCurrency,
                commissionAmount,
                sourceUserId: botId,
                title: "Commission from Paid media");

            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(affiliatePeerId));
            if (channel != null)
            {
                await BalancePushHelper.PushChannelRevenueStatusAsync(
                    objectMessageSender,
                    mongoDatabase,
                    affiliatePeerId,
                    PeerType.Channel,
                    channel.CreatorId,
                    ChannelRevenueHelper.StarsCurrency);
            }
        }
        else
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, affiliatePeerId, commissionAmount);
            await StarsBalanceHelper.AddTransactionAsync(
                mongoDatabase,
                affiliatePeerId,
                commissionAmount,
                title: "Commission from Paid media",
                peerUserId: botId);
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, affiliatePeerId);
        }

        var connectionsCol = mongoDatabase.GetCollection<BsonDocument>("connected_star_ref_bots");
        await connectionsCol.UpdateOneAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("bot_id", botId),
                affiliatePeerType == PeerType.User
                    ? Builders<BsonDocument>.Filter.Eq("peer_user_id", affiliatePeerId)
                    : Builders<BsonDocument>.Filter.Eq("peer_channel_id", affiliatePeerId)),
            Builders<BsonDocument>.Update.Inc("participants", 1).Inc("revenue", commissionAmount));
    }
}
