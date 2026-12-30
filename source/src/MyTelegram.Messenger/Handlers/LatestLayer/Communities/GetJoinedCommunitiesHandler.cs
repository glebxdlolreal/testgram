using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestGetJoinedCommunities;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.getJoinedCommunities</summary>
internal sealed class GetJoinedCommunitiesHandler(CommunityService communities) : RpcResultObjectHandler<Request, IChats>
{
    protected override Task<IChats> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.GetJoinedAsync(input);
}
