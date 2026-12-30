using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestTogglePeerLink;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.togglePeerLink</summary>
internal sealed class TogglePeerLinkHandler(CommunityService communities) : RpcResultObjectHandler<Request, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.LinkAsync(input, obj);
}
