using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Premium;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Join a channel/supergroup
/// Possible errors
/// Code Type Description
/// 400 CHANNELS_TOO_MUCH You have joined too many channels/supergroups.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_MONOFORUM_UNSUPPORTED <a href="https://corefork.telegram.org/api/channel#monoforums">Monoforums</a> do not support this feature.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_INVALID Invalid chat.
/// 420 FROZEN_METHOD_INVALID The current account is <a href="https://corefork.telegram.org/api/auth#frozen-accounts">frozen</a>, and thus cannot execute the specified action.
/// 400 INVITE_HASH_EMPTY The invite hash is empty.
/// 406 INVITE_HASH_EXPIRED The invite link has expired.
/// 400 INVITE_HASH_INVALID The invite hash is invalid.
/// 400 INVITE_REQUEST_SENT You have successfully requested to join this chat or channel.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 USERS_TOO_MUCH The maximum number of users has been exceeded (to create a chat, for example).
/// 400 USER_ALREADY_PARTICIPANT The user is already in the group.
/// 400 USER_CHANNELS_TOO_MUCH One of the users you tried to add is already in too many channels/supergroups.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.joinChannel"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class JoinChannelHandler(
    ICommandBus commandBus,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase,
    IPremiumLimitGuard premiumLimitGuard,
    IChannelInputResolver channelInputResolver, BotGuardService guard, Services.Communities.CommunityStore? communities = null)
    : RpcResultObjectHandler<RequestJoinChannel, MyTelegram.Schema.Messages.IChatInviteJoinResult>
{
    protected override async Task<MyTelegram.Schema.Messages.IChatInviteJoinResult> HandleCoreAsync(IRequestInput input, RequestJoinChannel obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        if (communities != null) await communities.CheckJoinAsync(channelId, input.UserId);
        var channelReadModel = await channelAppService.GetAsync(channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();

        // Private channels/groups (no username) can only be joined via an invite link,
        // except for discussion groups linked to a public channel or a channel the user is already in
        var hasPublicUsername = !string.IsNullOrEmpty(channelReadModel.UserName) ||
                                channelReadModel.Usernames?.Any(u => u.Active) == true;
        if (!hasPublicUsername)
        {
            var canJoinAsDiscussionGroup = false;
            if (!channelReadModel.Broadcast && channelReadModel.LinkedChatId is > 0)
            {
                var linkedChannel = await channelAppService.GetAsync((long?)channelReadModel.LinkedChatId.Value);
                if (linkedChannel is { IsDeleted: false })
                {
                    canJoinAsDiscussionGroup = !string.IsNullOrEmpty(linkedChannel.UserName) ||
                        linkedChannel.Usernames?.Any(u => u.Active) == true ||
                        await channelAppService.IsChannelMemberAsync(input.UserId, linkedChannel.ChannelId);
                }
            }

            if (!canJoinAsDiscussionGroup)
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }
        }

        var channelMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelReadModel.ChannelId, input.UserId));
        if (channelMemberReadModel != null)
        {
            // An expired ban must not keep the user out any more.
            if (BannedRightsHelper.IsCurrentlyKicked(channelMemberReadModel, CurrentDate))
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }
            else
            {
                if (!channelMemberReadModel.Left)
                {
                    RpcErrors.RpcErrors400.UserAlreadyParticipant.ThrowRpcError();
                }
            }
        }

        var channelHistoryMinId = 0;
        if (channelReadModel.HiddenPreHistory)
        {
            channelHistoryMinId = channelReadModel.TopMessageId;
        }

        var queue = channelReadModel.JoinRequest;
        if (queue && channelReadModel.GuardBotId.HasValue)
        {
            if (await queryProcessor.ProcessAsync(new GetJoinRequestQuery(channelId, input.UserId)) is { IsJoinRequestProcessed: false })
                RpcErrors.RpcErrors400.InviteRequestSent.ThrowRpcError();
            var decision = await guard.AskAsync(input, channelReadModel, null, new TChatInvitePublicJoinRequests());
            if (decision.View != null) return decision.View;
            queue = !decision.Approved;
        }
        if (queue)
        {
            var command = new CreateJoinChannelRequestCommand(JoinChannelId.Create(channelReadModel.ChannelId, input.UserId), input.ToRequestInfo(), channelReadModel.ChannelId, null);
            await commandBus.PublishAsync(command);
        }
        else
        {
            // channels_limit_default / _premium. See https://corefork.telegram.org/api/premium#doubled-limits
            await premiumLimitGuard.EnsureCanJoinChannelAsync(input.UserId);

            var command = new StartJoinChannelCommand(TempId.New, input.ToRequestInfo(), channelReadModel.ChannelId, channelReadModel.Broadcast, channelReadModel.TopMessageId, channelHistoryMinId);
            await commandBus.PublishAsync(command);

            // Log to admin log
            await AdminLogHelper.LogParticipantJoin(mongoDatabase, channelReadModel.ChannelId, input.UserId);

            // The command is asynchronous, so the membership read model still contains the old
            // state here. A normal join command is the successful membership transition; persist
            // the feed preference alongside it. Join-request flows intentionally do not set this
            // flag until an administrator accepts the request.
            if (obj.ForNews)
            {
                var collection = mongoDatabase.GetCollection<BsonDocument>("user_channel_news");
                var id = $"{input.UserId}:{channelReadModel.ChannelId}";
                await collection.ReplaceOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", id),
                    new BsonDocument
                    {
                        ["_id"] = id,
                        ["user_id"] = input.UserId,
                        ["channel_id"] = channelReadModel.ChannelId,
                        ["in_news"] = true,
                        ["date"] = CurrentDate,
                        ["updated_at"] = DateTime.UtcNow
                    },
                    new ReplaceOptions { IsUpsert = true });
            }
        }

        return null !;
    }
}
