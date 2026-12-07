using System.Text;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Used by the user to relay data from an opened <a href="https://corefork.telegram.org/api/bots/webapps">reply keyboard bot mini app</a> to the bot that owns it.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendWebViewData"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SendWebViewDataHandler(
    IBotWriteAccessService botWriteAccessService,
    IBlockCacheAppService blockCacheAppService,
    IEventBus eventBus) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendWebViewData, MyTelegram.Schema.IUpdates>
{
    private const int MaxDataBytes = 4096;

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSendWebViewData obj)
    {
        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        if (await blockCacheAppService.IsBlockedAsync(input.UserId, botReadModel.UserId))
        {
            RpcErrors.RpcErrors400.YouBlockedUser.ThrowRpcError();
        }

        var data = obj.Data ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(data) > MaxDataBytes)
        {
            RpcErrors.RpcErrors400.DataTooLong.ThrowRpcError();
        }

        // Stored as messageActionWebViewDataSentMe for the bot; MessageServiceMapper.ForViewer
        // converts it to messageActionWebViewDataSent (without data) for the sending user (isOut=true).
        // Routed to the command server so message ids do not collide with the query server.
        var action = new TMessageActionWebViewDataSentMe
        {
            Text = obj.ButtonText ?? string.Empty,
            Data = data
        };

        await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
            input.UserId,
            input.PermAuthKeyId,
            input.Layer,
            new Peer(PeerType.User, botReadModel.UserId),
            string.Empty,
            obj.RandomId != 0 ? obj.RandomId : Random.Shared.NextInt64(),
            SendMessageType.MessageService,
            MessageType.Text,
            MessageActionBytes: action.ToBytes(),
            ReplyRequestInfo: input.ToRequestInfo()));

        // The RPC result (containing the real allocated message ID & TMessageActionWebViewDataSent)
        // is replied by MessageDomainEventHandler once the command server finishes the saga.
        return null!;
    }
}
