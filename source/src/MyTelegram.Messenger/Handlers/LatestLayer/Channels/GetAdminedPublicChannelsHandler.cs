using MyTelegram.Messenger.Services.Premium;
namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Get <a href="https://corefork.telegram.org/api/channel">channels/supergroups/geogroups</a> we're admin in. Usually called when the user exceeds the <a href="https://corefork.telegram.org/constructor/config">limit</a> for owned public <a href="https://corefork.telegram.org/api/channel">channels/supergroups/geogroups</a>, and the user is given the choice to remove one of his channels/supergroups/geogroups.
/// Possible errors
/// Code Type Description
/// 400 CHANNELS_ADMIN_LOCATED_TOO_MUCH The user has reached the limit of public geogroups.
/// 400 CHANNELS_ADMIN_PUBLIC_TOO_MUCH You're admin of too many public channels, make some channels private to change the username of this channel.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getAdminedPublicChannels"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetAdminedPublicChannelsHandler(IQueryProcessor queryProcessor, IPhotoAppService photoAppService, IChatConverterService chatConverterService, IPremiumLimitGuard premiumLimitGuard, Services.Communities.CommunityStore communities) : RpcResultObjectHandler<RequestGetAdminedPublicChannels, IChats>
{
    protected override async Task<IChats> HandleCoreAsync(IRequestInput input, RequestGetAdminedPublicChannels obj)
    {
        // check_limit: "if the user has reached the limit of owned public channels ... instead of
        // returning the channel list one of the specified errors will be returned".
        if (obj.CheckLimit)
        {
            await premiumLimitGuard.EnsureCanOwnPublicChannelAsync(input.UserId);
        }

        var channelReadModels = await queryProcessor.ProcessAsync(
            new GetAdminedPublicChannelsQuery(input.UserId, obj.ByLocation, obj.ForPersonal, obj.ForCommunityPeer));
        if (obj.ForCommunityPeer)
        {
            var rows = await communities.LinkedAsync(channelReadModels.Select(c => c.ChannelId));
            var linked = rows.SelectMany(r => r.Links).Select(l => l.PeerId).ToHashSet();
            channelReadModels = channelReadModels.Where(c => !linked.Contains(c.ChannelId)).ToList();
        }
        var photoReadModels = await photoAppService.GetPhotosAsync(channelReadModels);
        var channelMemberReadModels = await queryProcessor.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(input.UserId, channelReadModels.Select(p => p.ChannelId).ToList()));
        var channels = await chatConverterService.ToChannelListResponseAsync(input, channelReadModels, photoReadModels, channelMemberReadModels);
        var myChannels = channels.Where(p => p is TChannel);
        return new TChats
        {
            Chats = [..myChannels]
        };
    }
}
