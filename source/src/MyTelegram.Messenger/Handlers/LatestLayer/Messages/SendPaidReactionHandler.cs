using MyTelegram.Services.Services;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Sends one or more <a href="https://corefork.telegram.org/api/reactions#paid-reactions">paid Telegram Star reactions</a>.
/// Possible errors
/// Code Type Description
/// 400 BALANCE_TOO_LOW The current balance is too low.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 REACTIONS_COUNT_INVALID The specified reactions count is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendPaidReaction"/> </c></para>
/// </summary>
internal sealed class SendPaidReactionHandler(
    ICommandBus commandBus,
    IAccessHashHelper2 accessHashHelper,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender,
    IAppConfigHelper appConfigHelper,
    IPaidReactionPrivacyAppService paidReactionPrivacyAppService,
    IChannelAppService channelAppService,
    IMessageAppService messageAppService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendPaidReaction, MyTelegram.Schema.IUpdates>
{

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSendPaidReaction obj)
    {
        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);

        if (peer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        if (!appConfigHelper.GetBoolValue("stars_paid_reactions_available", true))
            RpcErrors.RpcErrors400.ReactionsCountInvalid.ThrowRpcError();

        if (obj.Count <= 0)
            RpcErrors.RpcErrors400.ReactionsCountInvalid.ThrowRpcError();

        var amountMax = appConfigHelper.GetInt32Value("stars_paid_reaction_amount_max", 2500);
        if (obj.Count > amountMax)
            RpcErrors.RpcErrors400.ReactionsCountInvalid.ThrowRpcError();

        var channelReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
        if (channelReadModel == null)
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();

        // A paid reaction spends stars into the channel and shows on the post, so it requires
        // membership; GetPeer validates no access hash.
        if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
            return null!;

        await BannedRightsHelper.CheckReactionsAsync(queryProcessor, channelReadModel!, input.UserId, CurrentDate);
        if (!channelReadModel!.PaidReactionsEnabled)
            RpcErrors.RpcErrors400.ReactionsCountInvalid.ThrowRpcError();

        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(peer.PeerId, obj.MsgId)) as MessageReadModel;
        if (messageReadModel == null)
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();

        if (obj.RandomId == 0)
            RpcErrors.RpcErrors400.RandomIdInvalid.ThrowRpcError();

        var messageId = MessageId.Create(peer.PeerId, obj.MsgId);
        if (!await mongoDatabase.GetCollection<BsonDocument>("eventflow.events")
                .Find(Builders<BsonDocument>.Filter.Eq("AggregateId", messageId.Value)).AnyAsync())
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();

        var setting = obj.Private != null
            ? PaidReactionPrivacyConverter.FromTl(obj.Private, peerHelper, input.UserId)
            : await paidReactionPrivacyAppService.GetDefaultAsync(input.UserId);

        // A paid reaction attributed to a channel shows that channel as the donor on the top-reactors
        // leaderboard. FromTl accepts any channel id without proof, so verify the caller can actually
        // post as the named channel; otherwise fall back to the default attribution. Without this, a
        // one-star reaction could impersonate any channel on the server.
        if (setting.Type == PaidReactionPrivacyType.Peer && setting.PeerId != 0)
        {
            var sendAsPeer = new Peer(PeerType.Channel, setting.PeerId);
            if (!await messageAppService.IsValidSendAsPeerAsync(input.UserId, peer, sendAsPeer))
            {
                setting = new PaidReactionPrivacySetting(PaidReactionPrivacyType.Default);
            }
        }

        var settlement = new PaidReactionSettlement(mongoDatabase);
        var receipt = await settlement.OpenAsync(input.UserId, peer.PeerId, obj.MsgId, obj.RandomId, obj.Count, setting);
        if (receipt.GetValue("Completed", false).AsBoolean)
        {
            // This operation was already delivered. There are no new updates for this retry.
            return new TUpdates { Updates = [], Users = [], Chats = [], Date = CurrentDate };
        }

        var total = await settlement.SettleAsync(receipt);
        setting = new PaidReactionPrivacySetting((PaidReactionPrivacyType)receipt["Privacy"].ToInt32(), receipt["AsPeer"].ToInt64());
        await paidReactionPrivacyAppService.SetForMessageAsync(input.UserId, peer.PeerId, obj.MsgId, setting);
        var paid = new Reaction(input.UserId, null, null, CurrentDate, IsPaid: true,
            Anonymous: setting.Type == PaidReactionPrivacyType.Anonymous,
            AnonymousPeerId: setting.Type == PaidReactionPrivacyType.Peer ? setting.PeerId : 0);
        await commandBus.PublishAsync(new UpdateMessageReactionsCommand(messageId, input.ToRequestInfo(), input.UserId, [], paid, total));
        await settlement.CompleteAsync(receipt);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        await BalancePushHelper.PushChannelRevenueStatusAsync(objectMessageSender, mongoDatabase, channelReadModel,
            ChannelRevenueHelper.StarsCurrency);
        return null!;
    }
}
