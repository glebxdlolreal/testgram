using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestToggleParticipantBanned;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.toggleParticipantBanned</summary>
internal sealed class ToggleParticipantBannedHandler(CommunityService communities) : RpcResultObjectHandler<Request, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.BanAsync(input, obj);
}
