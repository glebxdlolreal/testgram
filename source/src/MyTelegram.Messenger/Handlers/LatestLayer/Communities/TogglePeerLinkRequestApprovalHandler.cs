using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestTogglePeerLinkRequestApproval;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.togglePeerLinkRequestApproval</summary>
internal sealed class TogglePeerLinkRequestApprovalHandler(CommunityService communities) : RpcResultObjectHandler<Request, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.ApproveAsync(input, obj.Community, obj.Peer, obj.Reject);
}
