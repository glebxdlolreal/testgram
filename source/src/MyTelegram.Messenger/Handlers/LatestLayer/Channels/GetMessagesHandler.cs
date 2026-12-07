using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Get <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a> messages
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 FROZEN_PARTICIPANT_MISSING The current account is <a href="https://corefork.telegram.org/api/auth#frozen-accounts">frozen</a>, and cannot access the specified peer.
/// 400 MESSAGE_IDS_EMPTY No message ids were provided.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 USER_BANNED_IN_CHANNEL You're banned from sending messages in supergroups/channels.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetMessagesHandler(
    IMessageAppService messageAppService,
    IChannelAppService channelAppService,
    IGetHistoryConverterService getHistoryConverterService,
    IFromMessagePeerResolver? fromMessagePeerResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestGetMessages, MyTelegram.Schema.Messages.IMessages>
{
    private const int MaxMessagesPerRequest = 200;

    protected override async Task<IMessages> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestGetMessages obj)
    {
        long channelId = 0;
        switch (obj.Channel)
        {
            case TInputChannel inputChannel:
                channelId = inputChannel.ChannelId;
                break;
            case TInputChannelFromMessage inputChannelFromMessage when fromMessagePeerResolver != null:
                channelId = await fromMessagePeerResolver.ResolveChannelIdAsync(
                    input,
                    inputChannelFromMessage.Peer,
                    inputChannelFromMessage.MsgId,
                    inputChannelFromMessage.ChannelId);
                break;
            default:
                RpcErrors.RpcErrors400.ChannelIdInvalid.ThrowRpcError();
                break;
        }

        var channelReadModel = await channelAppService.GetAsync(channelId);
        if (channelReadModel == null)
        {
            RpcErrors.RpcErrors400.ChannelIdInvalid.ThrowRpcError();
        }

        if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channelReadModel!))
        {
            return null!;
        }

        var idList = new List<int>();
        foreach (var inputMessage in obj.Id)
        {
            if (inputMessage is TInputMessageID inputMessageId)
            {
                idList.Add(inputMessageId.Id);
            }
        }

        var limit = Math.Max(50, Math.Min(MaxMessagesPerRequest, idList.Count));
        var getMessageOutput = await messageAppService.GetMessagesAsync(
            new GetMessagesInput(input.UserId, channelId, idList, new Peer(PeerType.Channel, channelId)) { Limit = limit });
        if (channelReadModel?.IsMonoforum == true &&
            !await MonoforumAccessHelper.CanManageAllTopicsAsync(channelReadModel, input.UserId, channelAppService))
        {
            getMessageOutput.MessageList = getMessageOutput.MessageList
                .Where(m => m.SavedPeerId?.PeerId == input.UserId)
                .ToList();
        }

        return getHistoryConverterService.ToMessages(input, getMessageOutput, input.Layer);
    }
}
