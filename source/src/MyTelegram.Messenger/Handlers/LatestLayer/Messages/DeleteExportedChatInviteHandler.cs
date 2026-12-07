using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Delete a chat invite
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 INVITE_HASH_EXPIRED The invite link has expired.
/// 400 INVITE_REVOKED_MISSING The specified invite link was already revoked or is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.deleteExportedChatInvite"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteExportedChatInviteHandler(IQueryProcessor queryProcessor, ICommandBus commandBus, IChannelAdminRightsChecker channelAdminRightsChecker, IChatInviteLinkHelper chatInviteLinkHelper, IChatInviteExportedConverterService chatInviteExportedConverterService, IMongoDatabase mongoDatabase) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeleteExportedChatInvite, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestDeleteExportedChatInvite obj)
    {
        if (obj.Peer is not TInputPeerChannel inputPeerChannel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            return null!;
        }

        var link = chatInviteLinkHelper.GetHashFromLink(obj.Link);
        var chatInviteReadModel = await queryProcessor.ProcessAsync(new GetChatInviteQuery(inputPeerChannel.ChannelId, link));
        if (chatInviteReadModel == null)
        {
            RpcErrors.RpcErrors400.InviteRevokedMissing.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(inputPeerChannel.ChannelId, input.UserId, (p) => p.InviteUsers, RpcErrors.RpcErrors403.ChatAdminRequired);

        // Non-creator admins can only delete their own invite links
        if (chatInviteReadModel!.AdminId != input.UserId)
        {
            await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(inputPeerChannel.ChannelId, input.UserId);
        }

        // Only a revoked link can be deleted; an active one has to be revoked first.
        if (!chatInviteReadModel.Revoked)
        {
            RpcErrors.RpcErrors400.InviteRevokedMissing.ThrowRpcError();
        }

        var command = new DeleteExportedInviteCommand(ChatInviteId.Create(inputPeerChannel.ChannelId, chatInviteReadModel.InviteId), input.ToRequestInfo());
        await commandBus.PublishAsync(command);

        var exportedInvite = await ChatInviteExportedFiller.ToExportedChatInviteAsync(
            chatInviteExportedConverterService, queryProcessor, chatInviteReadModel, input.Layer);
        await AdminLogHelper.LogExportedInviteDelete(mongoDatabase, inputPeerChannel.ChannelId, input.UserId, exportedInvite);

        return new TBoolTrue();
    }
}