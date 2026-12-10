using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Ai;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Summarize the text of an existing message using AI.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 FEATURE_DISABLED AI summarization is disabled or not configured on this server.
/// 400 MESSAGE_EMPTY The specified message has no text to summarize.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.summarizeText"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SummarizeTextHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IChannelAppService channelAppService,
    IAiTextService aiTextService,
    IAccessHashHelper2? accessHashHelper = null,
    IMessageConverterService? messageConverterService = null,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSummarizeText, MyTelegram.Schema.ITextWithEntities>
{
    protected override async Task<MyTelegram.Schema.ITextWithEntities> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestSummarizeText obj)
    {
        if (appConfigHelper != null && !appConfigHelper.GetBoolValue("summarize_enabled", true))
        {
            AiTextService.FeatureDisabledError.ThrowRpcError();
        }

        if (obj.Peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (accessHashHelper != null)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        }

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (obj.Id <= 0)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        if (peer!.PeerType == PeerType.Channel)
        {
            var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channelReadModel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (!await channelAppService.HasReadAccessAsync(input.UserId, channelReadModel!))
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }
        }

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var messageReadModel = await queryProcessor.ProcessAsync(
            new GetMessageByPeerIdAndMessageIdQuery(ownerPeerId, obj.Id));

        if (messageReadModel == null || !BelongsToPeer(messageReadModel, peer, input.UserId))
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        var messageText = messageReadModel!.Message;
        if (string.IsNullOrWhiteSpace(messageText) &&
            messageReadModel.EncryptedData is { Length: > 0 } &&
            messageConverterService != null)
        {
            messageText = messageConverterService.DecryptMessage(
                messageReadModel.OwnerPeerId,
                messageReadModel.MessageId,
                messageReadModel.EncryptedData);
        }

        if (string.IsNullOrWhiteSpace(messageText))
        {
            RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
        }

        return await aiTextService.SummarizeAsync(messageText, obj.ToLang, obj.Tone);
    }

    private static bool BelongsToPeer(IMessageReadModel message, Peer peer, long selfUserId)
    {
        return peer.PeerType switch
        {
            PeerType.Channel => message.ToPeerId == 0 || message.ToPeerId == peer.PeerId,
            PeerType.Chat => message.ToPeerId == 0 || message.ToPeerId == peer.PeerId,
            PeerType.Self => (message.ToPeerId == 0 && message.SenderPeerId == 0) ||
                             (message.ToPeerId == selfUserId &&
                              (message.SenderPeerId == selfUserId || message.SenderUserId == selfUserId)),
            PeerType.User => (message.ToPeerId == 0 && message.SenderPeerId == 0) ||
                             message.ToPeerId == peer.PeerId ||
                             message.SenderPeerId == peer.PeerId ||
                             message.SenderUserId == peer.PeerId,
            _ => false
        };
    }
}
