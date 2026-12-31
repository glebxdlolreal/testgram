using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Get info about a <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a> participant
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PARTICIPANT_ID_INVALID The specified participant ID is invalid.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// 400 USER_NOT_PARTICIPANT You're not a member of this supergroup/channel.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getParticipant"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetParticipantHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IChannelAppService channelAppService,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    IChannelInputResolver channelInputResolver, Services.Communities.CommunityService communities) : RpcResultObjectHandler<RequestGetParticipant, MyTelegram.Schema.Channels.IChannelParticipant>
{
    protected override async Task<MyTelegram.Schema.Channels.IChannelParticipant> HandleCoreAsync(IRequestInput input, RequestGetParticipant obj)
    {
        if (await communities.ParticipantAsync(input, obj) is { } community) return community;
        var peer = peerHelper.GetPeer(obj.Participant, input.UserId);
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var channelReadModel = await channelAppService.GetAsync(channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();

        if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel))
        {
            return null!;
        }

        // In a broadcast channel, only admins can query other participants
        if (peer.PeerId != input.UserId &&
            channelReadModel.Broadcast &&
            channelReadModel.CreatorId != input.UserId &&
            channelReadModel.AdminList.All(p => p.UserId != input.UserId))
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        var channelMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, peer.PeerId));
        if (channelMemberReadModel == null)
        {
            // Monoforums don't require joining - return a self participant
            if (channelReadModel.IsMonoforum)
            {
                var monoforumUser = await userConverterService.GetUserAsync(input, input.UserId, false, false);
                var monoforumPhoto = await photoAppService.GetAsync(channelReadModel.PhotoId);
                var monoforumChannel = await chatConverterService.ToChannelResponseAsync(input, channelReadModel, monoforumPhoto, null, true);
                return new MyTelegram.Schema.Channels.TChannelParticipant
                {
                    Chats = new TVector<IChat>(monoforumChannel),
                    Participant = new TChannelParticipantSelf { UserId = input.UserId, InviterId = input.UserId, Date = 0 },
                    Users = new TVector<IUser>(monoforumUser)
                };
            }

            // Item 9: when the caller asks about THEMSELVES in a public channel
            // they haven't joined yet (e.g. opened by deep-link), return a
            // channelParticipantLeft entry instead of erroring out with
            // USER_NOT_PARTICIPANT. Without this, clients block secondary calls
            // (messages.getStickers, etc.) thinking the user is banned.
            var isSelfQuery = peer.PeerId == input.UserId;
            var isPublicChannel = !string.IsNullOrEmpty(channelReadModel.UserName);
            if (isSelfQuery && isPublicChannel)
            {
                var selfUser = await userConverterService.GetUserAsync(input, input.UserId, false, false);
                var selfPhoto = await photoAppService.GetAsync(channelReadModel.PhotoId);
                var selfChannel = await chatConverterService.ToChannelResponseAsync(input, channelReadModel, selfPhoto, null, true);
                return new MyTelegram.Schema.Channels.TChannelParticipant
                {
                    Chats = new TVector<IChat>(selfChannel),
                    Participant = new TChannelParticipantLeft { Peer = new TPeerUser { UserId = input.UserId } },
                    Users = new TVector<IUser>(selfUser),
                };
            }

            RpcErrors.RpcErrors400.UserNotParticipant.ThrowRpcError();
        }

        var userId = channelMemberReadModel?.UserId ?? input.UserId;
        var user = await userConverterService.GetUserAsync(input, userId, false, false);
        var photoReadModel = await photoAppService.GetAsync(channelReadModel.PhotoId);
        var viewerMembership = userId == input.UserId
            ? channelMemberReadModel
            : await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, input.UserId));
        return await chatConverterService.ToChannelParticipantAsync(input, channelReadModel, photoReadModel,
            channelMemberReadModel!, viewerMembership, user);
    }
}
