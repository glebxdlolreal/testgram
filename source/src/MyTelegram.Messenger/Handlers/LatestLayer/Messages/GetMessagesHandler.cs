using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Services;
using RequestGetMessages = MyTelegram.Schema.Messages.RequestGetMessages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Returns the list of messages by their IDs.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetMessagesHandler(
    IMessageAppService messageAppService,
    IGetHistoryConverterService getHistoryConverterService)
    : RpcResultObjectHandler<RequestGetMessages, Schema.Messages.IMessages>
{
    private const int MaxMessagesPerRequest = 200;

    protected override async Task<IMessages> HandleCoreAsync(IRequestInput input, RequestGetMessages obj)
    {
        var range = MessageRangeContext.CurrentRange;
        var idList = new List<int>();
        foreach (var inputMessage in obj.Id)
        {
            if (inputMessage is TInputMessageID inputMessageId)
            {
                if (range != null && !range.Contains(inputMessageId.Id))
                {
                    continue;
                }

                idList.Add(inputMessageId.Id);
            }
        }

        if (idList.Count == 0)
        {
            return new TMessages
            {
                Chats = [],
                Messages = [],
                Users = [],
                Topics = []
            };
        }

        var limit = Math.Max(50, Math.Min(MaxMessagesPerRequest, idList.Count));
        var getMessageOutput = await messageAppService.GetMessagesAsync(
            new GetMessagesInput(input.UserId, input.UserId, idList, null) { Limit = limit });
        return getHistoryConverterService.ToMessages(input, getMessageOutput, input.Layer);
    }
}
