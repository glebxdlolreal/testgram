namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Channels;

/// <summary>
/// Modify the admin rights of a user in a <a href="https://corefork.telegram.org/api/channel">supergroup/channel</a>.
/// Possible errors
/// Code Type Description
/// 400 ADMINS_TOO_MUCH There are too many admins.
/// 400 ADMIN_RANK_EMOJI_NOT_ALLOWED An admin rank cannot contain emojis.
/// 400 ADMIN_RANK_INVALID The specified admin rank is invalid.
/// 400 BOTS_TOO_MUCH There are too many bots in this chat/channel.
/// 400 BOT_CHANNELS_NA Bots can't edit admin privileges.
/// 400 BOT_GROUPS_BLOCKED This bot can't be added to groups.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_MONOFORUM_UNSUPPORTED <a href="https://corefork.telegram.org/api/channel#monoforums">Monoforums</a> do not support this feature.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_INVITE_REQUIRED You do not have the rights to do this.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 406 FRESH_CHANGE_ADMINS_FORBIDDEN You were just elected admin, you can't add or modify other admins yet.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 403 RIGHT_FORBIDDEN Your admin rights do not allow you to do this.
/// 400 USERS_TOO_MUCH The maximum number of users has been exceeded (to create a chat, for example).
/// 400 USER_BLOCKED User blocked.
/// 403 USER_CHANNELS_TOO_MUCH One of the users you tried to add is already in too many channels/supergroups.
/// 400 USER_CREATOR For channels.editAdmin: you've tried to edit the admin rights of the owner, but you're not the owner; for channels.leaveChannel: you can't leave this channel, because you're its creator.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// 400 USER_KICKED This user was kicked from this supergroup/channel.
/// 403 USER_NOT_MUTUAL_CONTACT The provided user is not a mutual contact.
/// 403 USER_PRIVACY_RESTRICTED The user's privacy settings do not allow you to do this.
/// 403 USER_RESTRICTED You're spamreported, you can't create channels or chats.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.editAdmin"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditAdminHandler(
    ICommandBus commandBus,
    IChannelAppService channelAppService,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestEditAdmin, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestEditAdmin obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var channelReadModel = await channelAppService.GetAsync(channelId);

        AdminRankHelper.ValidateOrThrow(obj.Rank);

        // Without add_admins the user is not allowed to touch admins at all…
        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.AddAdmins);

        // …and with it, they may only hand out rights they hold themselves.
        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p =>
            {
                if (obj.AdminRights.ChangeInfo && !p.ChangeInfo)
                {
                    return false;
                }

                if (obj.AdminRights.PostMessages && !p.PostMessages)
                {
                    return false;
                }

                if (obj.AdminRights.EditMessages && !p.EditMessages)
                {
                    return false;
                }

                if (obj.AdminRights.DeleteMessages && !p.DeleteMessages)
                {
                    return false;
                }

                if (obj.AdminRights.BanUsers && !p.BanUsers)
                {
                    return false;
                }

                if (obj.AdminRights.InviteUsers && !p.InviteUsers)
                {
                    return false;
                }

                if (obj.AdminRights.PinMessages && !p.PinMessages)
                {
                    return false;
                }

                if (obj.AdminRights.Anonymous && !p.Anonymous)
                {
                    return false;
                }

                if (obj.AdminRights.ManageCall && !p.ManageCall)
                {
                    return false;
                }

                if (obj.AdminRights.Other && !p.Other)
                {
                    return false;
                }

                if (obj.AdminRights.ManageTopics && !p.ManageTopics)
                {
                    return false;
                }

                if (obj.AdminRights.PostStories && !p.PostStories)
                {
                    return false;
                }

                if (obj.AdminRights.EditStories && !p.EditStories)
                {
                    return false;
                }

                if (obj.AdminRights.DeleteStories && !p.DeleteStories)
                {
                    return false;
                }

                if (obj.AdminRights.ManageDirectMessages && !p.ManageDirectMessages)
                {
                    return false;
                }

                if (obj.AdminRights.ManageRanks && !p.ManageRanks ||
                    obj.AdminRights is TChatAdminRights { ManageWelcomeMessages: true } && !p.ManageWelcomeMessages)
                {
                    return false;
                }

                return true;
            }, RpcErrors.RpcErrors403.RightForbidden);
            var peer = peerHelper.GetPeer(obj.UserId, input.UserId);
            if (peer.PeerId == channelReadModel.CreatorId && input.UserId != channelReadModel.CreatorId)
            {
                RpcErrors.RpcErrors400.UserCreator.ThrowRpcError();
            }

            var chatInviteReadModel = await queryProcessor.ProcessAsync(new GetPermanentChatInviteQuery(channelReadModel.ChannelId, peer.PeerId));
            var isBot = peerHelper.IsBotUser(peer.PeerId);
            var shouldCreatePermanentChatInvite = chatInviteReadModel == null;
            var channelMember = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, peer.PeerId));

            // Create admin log entry
            var prevParticipant = channelMember != null && channelMember.AdminRights != 0
                ? new MyTelegram.Schema.TChannelParticipantAdmin
                {
                    UserId = peer.PeerId,
                    AdminRights = new TChatAdminRights
                    {
                        Flags = channelMember.AdminRights
                    },
                    Rank = channelMember.Rank,
                    PromotedBy = channelMember.PromotedBy ?? 0,
                    Date = channelMember.Date
                }
                : (MyTelegram.Schema.IChannelParticipant)new MyTelegram.Schema.TChannelParticipant
                {
                    UserId = peer.PeerId,
                    Date = channelMember?.Date ?? CurrentDate
                };

            var newParticipant = new MyTelegram.Schema.TChannelParticipantAdmin
            {
                UserId = peer.PeerId,
                AdminRights = obj.AdminRights,
                Rank = obj.Rank,
                PromotedBy = input.UserId,
                Date = CurrentDate
            };

            // The promoted admin may be edited again by whoever promoted them, and always by the owner.
            var canEdit = input.UserId == channelReadModel.CreatorId ||
                          channelMember?.PromotedBy == input.UserId ||
                          channelMember?.AdminRights == 0;

            var command = new EditChannelAdminCommand(ChannelId.Create(channelId), input.ToRequestInfo(), input.UserId, canEdit, peer.PeerId, isBot, channelMember != null, new ChatAdminRights(obj.AdminRights.Flags), obj.Rank, CurrentDate, shouldCreatePermanentChatInvite);
            await commandBus.PublishAsync(command);

            // Logged only once the command went through, so a rejected change leaves no admin log entry.
            // A change that only touches the custom title has its own constructor, which is what the
            // edit_rank filter of channelAdminLogEventsFilter selects.
            var prevRank = channelMember?.Rank ?? string.Empty;
            var newRank = obj.Rank ?? string.Empty;
            // A brand-new admin is a promotion even when the rights happen to compare equal, so the
            // edit_rank shortcut only applies to someone who already held admin rights.
            var wasAdmin = (channelMember?.AdminRights ?? 0) != 0;
            var rightsUnchanged = (channelMember?.AdminRights ?? 0) == obj.AdminRights.Flags;

            if (wasAdmin && rightsUnchanged && !string.Equals(prevRank, newRank, StringComparison.Ordinal))
            {
                await Helpers.AdminLogHelper.LogParticipantEditRank(mongoDatabase, channelId,
                    input.UserId, peer.PeerId, prevRank, newRank);
            }
            else
            {
                await Helpers.AdminLogHelper.LogEditAdmin(mongoDatabase, channelId, input.UserId, prevParticipant, newParticipant);
            }

            return null !;
    }
}