using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestGetParticipantJoinedChats;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.getParticipantJoinedChats</summary>
internal sealed class GetParticipantJoinedChatsHandler(CommunityService communities) : RpcResultObjectHandler<Request, Schema.Communities.IParticipantJoinedChats>
{
    protected override Task<Schema.Communities.IParticipantJoinedChats> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.ParticipantChatsAsync(input, obj);
}
