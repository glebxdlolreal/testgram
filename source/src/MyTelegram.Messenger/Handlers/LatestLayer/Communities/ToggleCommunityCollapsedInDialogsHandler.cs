using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestToggleCommunityCollapsedInDialogs;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.toggleCommunityCollapsedInDialogs</summary>
internal sealed class ToggleCommunityCollapsedInDialogsHandler(CommunityService communities) : RpcResultObjectHandler<Request, IUpdates>
{
    protected override Task<IUpdates> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.CollapseAsync(input, obj);
}
