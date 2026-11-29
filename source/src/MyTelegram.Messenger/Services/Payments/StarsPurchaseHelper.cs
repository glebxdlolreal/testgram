using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Services.Services;
namespace MyTelegram.Messenger.Services.Payments;

/// <summary>
/// Settles Stars bought for money: credits the buyer, or the friend they are a gift for, who then gets
/// the <c>messageActionGiftStars</c> service message from the buyer.
/// See https://corefork.telegram.org/api/stars#buying-or-gifting-stars
/// </summary>
public static class StarsPurchaseHelper
{
    /// <summary>
    /// The user Stars are bought for in <c>inputStorePaymentStarsGift</c> / <c>payments.getStarsGiftOptions</c>:
    /// an existing account, not deleted (<c>INPUT_USER_DEACTIVATED</c>) and not a bot (<c>USER_ID_INVALID</c>).
    /// </summary>
    public static async Task<long> ResolveGiftRecipientAsync(IRequestInput input, IInputUser inputUser,
        IPeerHelper peerHelper, IQueryProcessor queryProcessor)
    {
        if (inputUser is TInputUserSelf)
        {
            return input.UserId;
        }

        var peer = inputUser is TInputUser { UserId: var id } ? new Peer(PeerType.User, id) : peerHelper.GetPeer(inputUser, input.UserId);
        if (peer.PeerType is not (PeerType.User or PeerType.Self) || peer.PeerId <= 0)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (peer.PeerId == input.UserId)
        {
            return input.UserId;
        }

        var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(peer.PeerId));
        if (user == null || user.Bot)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (user!.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
        }

        return peer.PeerId;
    }

    public static async Task CreditAsync(IMongoDatabase mongoDatabase, IMessageAppService messageAppService,
        IObjectMessageSender objectMessageSender, IRequestInput input,
        long recipientUserId, long stars, string currency, long amount, string transactionId)
    {
        var isGift = recipientUserId > 0 && recipientUserId != input.UserId;
        var creditUserId = isGift ? recipientUserId : input.UserId;

        await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, creditUserId, stars);

        // The buyer paid money, not Stars, so only the credited wallet gets a ledger row: the buyer's
        // own history keeps adding up to their balance.
        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, creditUserId, stars,
            gift: isGift,
            title: isGift ? $"Gift {stars} Stars" : $"Top-up: {stars} stars",
            peerUserId: isGift ? input.UserId : null,
            peerKind: isGift ? null : StarsTransactionPeerKind.PremiumBot,
            transactionId: transactionId);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, creditUserId);

        if (!isGift)
        {
            return;
        }

        await messageAppService.SendMessageAsync([new SendMessageInput(
            // Its own request: a send saga is keyed by the request id, so a second message sent on the
            // caller's request would merge into the first one and be lost.
            input.ToRequestInfo() with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
            input.UserId,
            new Peer(PeerType.User, recipientUserId),
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: new TMessageActionGiftStars
            {
                Currency = currency,
                Amount = amount,
                Stars = stars,
                TransactionId = transactionId,
            })]);
    }
}
