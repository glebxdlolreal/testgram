using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>See https://corefork.telegram.org/method/bots.setJoinChatResults</summary>
internal sealed class SetJoinChatResultsHandler(BotGuardService guard)
    : RpcResultObjectHandler<Schema.Bots.RequestSetJoinChatResults, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, Schema.Bots.RequestSetJoinChatResults obj)
    {
        await guard.DecideAsync(input.UserId, obj.QueryId, obj.Result);
        return new TBoolTrue();
    }
}
