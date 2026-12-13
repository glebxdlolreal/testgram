using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Deletes a user from a chat and sends a service message on it.
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// 400 USER_NOT_PARTICIPANT You're not a member of this supergroup/channel.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.deleteChatUser"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteChatUserHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteChatUser, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestDeleteChatUser obj)
    {
        if (obj.ChatId <= 0)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)obj.ChatId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        var targetUserId = await ResolveTargetUserIdAsync(input, obj.UserId);
        if (targetUserId <= 0)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (targetUserId != input.UserId)
        {
            var targetUser = await userAppService.GetAsync((long?)targetUserId);
            if (targetUser == null)
            {
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            }

            if (targetUser!.IsDeleted == true)
            {
                RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
            }
        }

        var channelMember = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(obj.ChatId, targetUserId));
        if (channelMember == null || channelMember.Left || channelMember.Kicked)
        {
            RpcErrors.RpcErrors400.UserNotParticipant.ThrowRpcError();
        }

        if (targetUserId == input.UserId)
        {
            var leaveCommand = new LeaveChannelCommand(
                ChannelMemberId.Create(obj.ChatId, input.UserId),
                input.ToRequestInfo(),
                obj.ChatId,
                input.UserId,
                !channelReadModel.IsMonoforum);
            await commandBus.PublishAsync(leaveCommand);
            await AdminLogHelper.LogParticipantLeave(mongoDatabase, obj.ChatId, input.UserId);
        }
        else
        {
            await channelAdminRightsChecker.CheckAdminRightAsync(
                obj.ChatId,
                input.UserId,
                p => p.BanUsers,
                RpcErrors.RpcErrors400.ChatAdminRequired);

            if (targetUserId == channelReadModel!.CreatorId)
            {
                RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
            }

            var targetAdmin = channelReadModel.AdminList.FirstOrDefault(p => p.UserId == targetUserId);
            if (targetAdmin != null &&
                channelReadModel.CreatorId != input.UserId &&
                targetAdmin.PromotedBy != input.UserId)
            {
                RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
            }

            var kickSchemaRights = new TChatBannedRights
            {
                ViewMessages = true,
                UntilDate = 0
            };
            kickSchemaRights.Flags = kickSchemaRights.CalculateFlags();
            var kickRights = ChatBannedRights.FromValue(kickSchemaRights.Flags, 0);

            var prevParticipant = channelMember!.BannedRights != 0
                ? new MyTelegram.Schema.TChannelParticipantBanned
                {
                    Peer = new TPeerUser { UserId = targetUserId },
                    BannedRights = new TChatBannedRights
                    {
                        Flags = channelMember.BannedRights,
                        UntilDate = channelMember.UntilDate
                    },
                    KickedBy = channelMember.KickedBy,
                    Date = channelMember.Date
                }
                : (MyTelegram.Schema.IChannelParticipant)new MyTelegram.Schema.TChannelParticipant
                {
                    UserId = targetUserId,
                    Date = channelMember.Date
                };

            var newParticipant = new MyTelegram.Schema.TChannelParticipantBanned
            {
                Peer = new TPeerUser { UserId = targetUserId },
                BannedRights = kickSchemaRights,
                KickedBy = input.UserId,
                Date = CurrentDate
            };

            var editBannedCommand = new EditBannedCommand(
                ChannelMemberId.Create(obj.ChatId, targetUserId),
                input.ToRequestInfo(),
                input.UserId,
                obj.ChatId,
                targetUserId,
                kickRights);
            await commandBus.PublishAsync(editBannedCommand);
            await AdminLogHelper.LogEditBanned(mongoDatabase, obj.ChatId, input.UserId, prevParticipant, newParticipant);
        }

        if (obj.RevokeHistory)
        {
            var messageIds = (await queryProcessor.ProcessAsync(
                new GetMessageIdListByUserIdQuery(obj.ChatId, targetUserId, MyTelegramConsts.ClearHistoryDefaultPageSize))).ToList();
            if (messageIds.Count > 0)
            {
                var newTopMessageId = await queryProcessor.ProcessAsync(new GetTopMessageIdQuery(obj.ChatId, messageIds));
                var detachedRequestInfo = input.ToRequestInfo() with
                {
                    ReqMsgId = 0,
                    RequestId = Guid.NewGuid()
                };
                var deleteHistoryCommand = new StartDeleteParticipantHistoryCommand(
                    TempId.New,
                    detachedRequestInfo,
                    obj.ChatId,
                    messageIds,
                    newTopMessageId);
                await commandBus.PublishAsync(deleteHistoryCommand);
            }
        }

        return null!;
    }

    private async Task<long> ResolveTargetUserIdAsync(IRequestInput input, IInputUser inputUser)
    {
        switch (inputUser)
        {
            case TInputUserSelf:
                return input.UserId;
            case TInputUser user:
                if (user.UserId != input.UserId)
                {
                    await accessHashHelper2.CheckAccessHashAsync(input, user);
                }
                return user.UserId;
            case TInputUserFromMessage fromMessage:
                return await fromMessagePeerResolver.ResolveUserIdAsync(
                    input,
                    fromMessage.Peer,
                    fromMessage.MsgId,
                    fromMessage.UserId);
            default:
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                return 0;
        }
    }
}
