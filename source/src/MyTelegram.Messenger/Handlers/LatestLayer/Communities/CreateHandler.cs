using MyTelegram.Messenger.Services.Communities;
using Request = MyTelegram.Schema.Communities.RequestCreate;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>See https://corefork.telegram.org/method/communities.create</summary>
internal sealed class CreateHandler(CommunityService communities) : RpcResultObjectHandler<Request, IUpdates>
{
    protected override Task<IUpdates> HandleCoreAsync(IRequestInput input, Request obj) =>
        communities.CreateAsync(input, obj);
}
