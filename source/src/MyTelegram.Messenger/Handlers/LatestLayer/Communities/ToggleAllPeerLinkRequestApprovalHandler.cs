using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestToggleAllPeerLinkRequestApproval;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.toggleAllPeerLinkRequestApproval</summary>
internal sealed class ToggleAllPeerLinkRequestApprovalHandler(CommunityService communities) : RpcResultObjectHandler<Request, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.ApproveAsync(input, obj.Community, null, obj.Reject);
}
