using MyTelegram.Messenger.Services.Ai;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>Fetch the full rich message. See https://corefork.telegram.org/method/messages.getRichMessage</summary>
internal sealed class GetRichMessageHandler(IAiMessageAccess access, IMessageAppService messages, IGetHistoryConverterService converter)
    : RpcResultObjectHandler<RequestGetRichMessage, IMessages>
{
    protected override async Task<IMessages> HandleCoreAsync(IRequestInput input, RequestGetRichMessage obj)
    {
        var (peer, rows) = await access.ReadAsync(input, obj.Peer, [obj.Id]);
        var output = await messages.GetMessagesAsync(new GetMessagesInput(input.UserId, rows[0].OwnerPeerId, [obj.Id], peer));
        return converter.ToMessages(input, output);
    }
}
