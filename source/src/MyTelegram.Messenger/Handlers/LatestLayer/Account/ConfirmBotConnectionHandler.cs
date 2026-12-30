
using MyTelegram.Messenger.Services.Business;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>See https://corefork.telegram.org/method/account.confirmBotConnection</summary>
internal sealed class ConfirmBotConnectionHandler(IBusinessConnectionStore store, IAccessHashHelper2 hashes,
    IFromMessagePeerResolver contexts)
    : RpcResultObjectHandler<RequestConfirmBotConnection, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestConfirmBotConnection obj)
    {
        long botId = 0;
        if (obj.BotId is TInputUser bot)
        {
            await hashes.CheckAccessHashAsync(input, bot);
            botId = bot.UserId;
        }
        else if (obj.BotId is TInputUserFromMessage context)
            botId = await contexts.ResolveUserIdAsync(input, context.Peer, context.MsgId, context.UserId);

        var connection = await store.GetByUserAsync(input.UserId);
        if (botId <= 0 || connection?.BotId != botId ||
            !await store.ConfirmAsync(input.UserId, botId, connection.ConnectionId))
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();

        return new TBoolTrue();
    }
}
