using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestGetPeerLinkRequests;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.getPeerLinkRequests</summary>
internal sealed class GetPeerLinkRequestsHandler(CommunityService communities) : RpcResultObjectHandler<Request, Schema.Communities.IPeerLinkRequests>
{
    protected override Task<Schema.Communities.IPeerLinkRequests> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.RequestsAsync(input, obj);
}
