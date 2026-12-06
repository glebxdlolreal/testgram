namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Find out if a media message's caption can be edited
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 403 MESSAGE_AUTHOR_REQUIRED Message author required.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getMessageEditData"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetMessageEditDataHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IChannelAppService channelAppService,
    IOptions<MyTelegramMessengerServerOptions> options)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetMessageEditData, MyTelegram.Schema.Messages.IMessageEditData>
{
    protected override async Task<MyTelegram.Schema.Messages.IMessageEditData> HandleCoreAsync(
        IRequestInput input,
        RequestGetMessageEditData obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var ownerPeerId = peer!.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var message = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(ownerPeerId, obj.Id).Value),
            default);

        if (message == null)
        {
            return new TMessageEditData { Caption = false };
        }

        var hasEditPermission = message.SenderUserId == input.UserId;
        var hasUnlimitedEditWindow = peer.PeerType == PeerType.Self ||
                                     (peer.PeerType == PeerType.User && peer.PeerId == input.UserId);

        if (peer.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync(peer.PeerId);
            if (channel != null)
            {
                var isCreatorOrEditAdmin = channel.CreatorId == input.UserId ||
                                           channel.AdminList.Any(a => a.UserId == input.UserId && a.AdminRights.EditMessages);
                if (channel.Broadcast)
                {
                    // Broadcast channel posts are editable by the creator and admins with EditMessages
                    // without the 48-hour user edit window.
                    hasEditPermission = isCreatorOrEditAdmin ||
                                        (message.SenderUserId == input.UserId &&
                                         channel.AdminList.Any(a => a.UserId == input.UserId && a.AdminRights.PostMessages));
                    hasUnlimitedEditWindow = true;
                }
                else if (isCreatorOrEditAdmin)
                {
                    hasEditPermission = true;
                }
            }
        }

        var withinWindow = hasUnlimitedEditWindow || message.Date + options.Value.EditTimeLimit > CurrentDate;
        var media = message.Media2 ?? message.Media?.ToTObject<IMessageMedia>();
        var hasEditableMediaCaption = media is not null and not TMessageMediaEmpty
                                      and not TMessageMediaDice
                                      and not TMessageMediaPoll
                                      and not TMessageMediaToDo;

        return new TMessageEditData
        {
            Caption = hasEditPermission && withinWindow && hasEditableMediaCaption
        };
    }
}
