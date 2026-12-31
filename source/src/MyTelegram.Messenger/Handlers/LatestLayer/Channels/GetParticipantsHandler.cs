using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Get the participants of a <a href="https://corefork.telegram.org/api/channel">supergroup/channel</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_MONOFORUM_UNSUPPORTED <a href="https://corefork.telegram.org/api/channel#monoforums">Monoforums</a> do not support this feature.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getParticipants"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetParticipantsHandler(
    IQueryProcessor queryProcessor,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IRpcErrorHelper rpcErrorHelper,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IChannelAppService channelAppService,
    IChannelInputResolver channelInputResolver, Services.Communities.CommunityService communities) : RpcResultObjectHandler<RequestGetParticipants, IChannelParticipants>
{
    protected override async Task<IChannelParticipants> HandleCoreAsync(IRequestInput input, RequestGetParticipants obj)
    {
        if (await communities.ParticipantsAsync(input, obj) is { } community) return WithHash(community, obj.Hash);
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var channelReadModel = await channelAppService.GetAsync(channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();
        var participants = new TChannelParticipants
        {
            Chats = new TVector<IChat>(),
            Count = channelReadModel.ParticipantsCount ?? 0,
            Participants = new TVector<MyTelegram.Schema.IChannelParticipant>(),
            Users = new TVector<IUser>()
        };
        if (channelReadModel.Broadcast)
        {
            if (channelReadModel.CreatorId != input.UserId && channelReadModel.AdminList.FirstOrDefault(p => p.UserId == input.UserId) == null)
            {
                return participants;
            }
        }
        else
        {
            if (channelReadModel.ParticipantsHidden)
            {
                if (!await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, input.UserId, p => p.ChangeInfo))
                {
                    return participants;
                }
            }

            // Private group or discussion group of a private channel (monoforums don't require joining)
            if (string.IsNullOrEmpty(channelReadModel.UserName) && !channelReadModel.IsMonoforum)
            {
                await channelAppService.CheckPrivateChannelAccessAsync(input.UserId, channelId);
            }
        }

        var channelMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelReadModel.ChannelId, input.UserId));
        bool isAdmin = channelReadModel.CreatorId == input.UserId || (channelMemberReadModel != null && channelMemberReadModel.AdminRights != 0 && channelMemberReadModel.IsAdmin);
        var onlyAdmin = false;
        var onlyBanned = false;
        var onlyBots = false;
        var onlyKicked = false;
        string? keyword = null;
        switch (obj.Filter)
        {
            case TChannelParticipantsAdmins:
                onlyAdmin = true;
                break;
            case TChannelParticipantsBanned:
                if (!isAdmin)
                {
                    return participants;
                }

                onlyBanned = true;
                break;
            case TChannelParticipantsBots:
                onlyBots = true;
                break;
            case TChannelParticipantsContacts:
                break;
            case TChannelParticipantsKicked channelParticipantsKicked:
                if (!isAdmin)
                {
                    return participants;
                }

                onlyKicked = true;
                keyword = channelParticipantsKicked.Q;
                break;
            case TChannelParticipantsMentions:
                break;
            case TChannelParticipantsRecent:
                break;
            case TChannelParticipantsSearch channelParticipantsSearch:
                keyword = channelParticipantsSearch.Q;
                break;
        }

        var limit = obj.Limit is > 0 and <= 200 ? obj.Limit : 200;
        var channelMemberReadModels = await queryProcessor.ProcessAsync(new GetChannelMembersByChannelIdQuery(channelId, [], obj.Offset, limit, onlyAdmin, onlyBots, onlyKicked, onlyBanned, keyword));
        var participantCount = channelReadModel.ParticipantsCount ?? 0;
        if (!isAdmin)
        {
            // Remove anonymous admin
            var newChannelMemberReadModels = channelMemberReadModels.ToList();
            newChannelMemberReadModels.RemoveAll(p =>
            {
                if (p is { IsAdmin: true, IsBot: false })
                {
                    var anonymous = (p.AdminRights & (1 << 10)) != 0;
                    if (anonymous)
                    {
                        participantCount--;
                    }

                    return anonymous;
                }

                return false;
            });
            channelMemberReadModels = newChannelMemberReadModels;
        }

        if (channelMemberReadModels.Count == 0)
        {
            return participants;
        }

        var forceNotLeft = false;
        var userIds = channelMemberReadModels.Select(p => p.UserId).ToList();
        if (channelMemberReadModel != null)
        {
            userIds.Add(channelMemberReadModel.InviterId);
            if (channelMemberReadModel is { Kicked: false, Left: false })
            {
                forceNotLeft = true;
            }
        }

        var users = await userConverterService.GetUserListAsync(input, userIds, false, false);
        var photoReadModel = await photoAppService.GetAsync(channelReadModel.PhotoId);
        var result = await chatConverterService.ToChannelParticipantsAsync(input, channelReadModel, photoReadModel, participantCount, channelMemberReadModels, users, input.DeviceType, forceNotLeft);
        return WithHash(result, obj.Hash);
    }

    private static IChannelParticipants WithHash(IChannelParticipants result, long hash)
    {
        if (hash == 0 || result is not TChannelParticipants page)
        {
            return result;
        }

        var ids = page.Participants.Select(p => p switch
        {
            MyTelegram.Schema.TChannelParticipant member => member.UserId,
            TChannelParticipantSelf self => self.UserId,
            TChannelParticipantCreator creator => creator.UserId,
            TChannelParticipantAdmin admin => admin.UserId,
            TChannelParticipantBanned { Peer: TPeerUser user } => user.UserId,
            TChannelParticipantLeft { Peer: TPeerUser user } => user.UserId,
            _ => 0L
        }).ToList();
        return !ids.Contains(0) && VectorHashHelper.ComputeHash(ids) == hash
            ? new TChannelParticipantsNotModified()
            : result;
    }
}
