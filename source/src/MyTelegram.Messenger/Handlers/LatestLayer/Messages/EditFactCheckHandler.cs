using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Edit/create a <a href="https://corefork.telegram.org/api/factcheck">fact-check</a> on a message. Can only be used by independent fact-checkers as specified by the <a href="https://corefork.telegram.org/api/config#can-edit-factcheck">appConfig.can_edit_factcheck</a> configuration flag.
/// Possible errors
/// Code Type Description
/// 400 BOT_METHOD_INVALID This method can't be used by a bot.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ACTION_FORBIDDEN You cannot execute this action.
/// 400 ENTITIES_TOO_LONG You provided too many styled message entities.
/// 400 ENTITY_BOUNDS_INVALID A specified entity offset or length is invalid.
/// 400 INPUT_TEXT_TOO_LONG The provided fact-check text exceeds appConfig.factcheck_length_limit.
/// 400 MESSAGE_EMPTY The provided fact-check text is empty.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editFactCheck"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class EditFactCheckHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IFactCheckService factCheckService,
    IFactCheckUpdatePublisher factCheckUpdatePublisher,
    IMongoDatabase mongoDatabase,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditFactCheck, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestEditFactCheck obj)
    {
        if (peerHelper.IsBotUser(input.UserId))
        {
            RpcErrors.RpcErrors400.BotMethodInvalid.ThrowRpcError();
        }

        var editor = await factCheckService.GetEditorInfoAsync(input.UserId);
        if (!editor.CanEdit)
        {
            RpcErrors.RpcErrors403.ChatActionForbidden.ThrowRpcError();
        }

        var sanitizedText = FactCheckHelper.PrepareFactCheckText(obj.Text, appConfigHelper);

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var channel = await channelAppService.GetAsync((long?)peer!.PeerId);
        if (channel == null || !channel.Broadcast || channel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (channel!.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        var member = await queryProcessor.ProcessAsync(
            new GetChannelMemberByUserIdQuery(channel.ChannelId, input.UserId));
        if (member is { Kicked: true })
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (string.IsNullOrEmpty(channel.UserName) &&
            member is not { Left: false, Kicked: false } &&
            channel.CreatorId != input.UserId)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (obj.MsgId <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var messageReadModel = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(channel.ChannelId, obj.MsgId).Value));
        if (messageReadModel == null || !FactCheckHelper.CanMessageHaveFactCheck(messageReadModel))
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var doc = await FactCheckHelper.UpsertAsync(
            mongoDatabase,
            channel.ChannelId,
            obj.MsgId,
            sanitizedText,
            editor.CountryCode,
            input.UserId,
            CurrentDate);

        var fullFactCheck = FactCheckHelper.ToFactCheck(doc, needCheck: false);
        return await factCheckUpdatePublisher.PublishChannelFactCheckUpdateAsync(
            input,
            channel,
            messageReadModel!,
            fullFactCheck,
            CurrentDate);
    }
}
