using MyTelegram.Services.Extensions;

namespace MyTelegram.Messenger.Handlers;

/// <summary>
/// Re-sends cached responses for requested <c>msg_ids</c> when available in <see cref="IRpcAnswerStore"/>,
/// and reports real status bytes via <see cref="TMsgsStateInfo"/> for any unavailable/unknown messages.
/// <para><c>See <a href="https://corefork.telegram.org/mtproto/service_messages_about_messages#request-to-re-send-messages"/></c></para>
/// </summary>
internal sealed class MsgResendReqHandler(
    IRpcAnswerStore rpcAnswerStore,
    IInvokeAfterMsgProcessor invokeAfterMsgProcessor,
    IMessageQueueProcessor<ISessionMessage> sessionMessageQueueProcessor,
    ILogger<MsgResendReqHandler> logger) : BaseObjectHandler<TMsgResendReq, IObject>
{
    protected override async Task<IObject> HandleCoreAsync(IRequestInput input,
        TMsgResendReq obj)
    {
        var msgIds = obj.MsgIds;
        var requestedCount = msgIds?.Count ?? 0;
        if (requestedCount == 0)
        {
            return new TMsgsStateInfo { Info = string.Empty, ReqMsgId = input.ReqMsgId };
        }

        var resentCount = 0;
        var statuses = new char[requestedCount];
        for (var i = 0; i < requestedCount; i++)
        {
            var msgId = msgIds![i];
            var entry = await rpcAnswerStore.TryGetAsync(input.AuthKeyId, msgId);
            if (entry is { State: RpcAnswerState.Completed, PayloadBytes.Length: > 0 })
            {
                sessionMessageQueueProcessor.Enqueue(
                    new DataResultResponseReceivedEvent(
                        input.ConnectionId,
                        input.PermAuthKeyId,
                        input.AuthKeyId,
                        input.SessionId,
                        msgId,
                        entry.PayloadBytes),
                    input.PermAuthKeyId);
                resentCount++;
                statuses[i] = (char)MessageStateInfoHelper.ProcessedWithResponseStatus;
            }
            else
            {
                statuses[i] = (char)MessageStateInfoHelper.ComputeStatusByte(
                    entry?.State ?? RpcAnswerState.Unknown,
                    invokeAfterMsgProcessor.ExistsInRecentMessageId(msgId),
                    msgId,
                    input.ReqMsgId);
            }
        }

        logger.LogInformation(
            "Processed msg_resend_req: reqMsgId={ReqMsgId}, requestedCount={RequestedCount}, resentCount={ResentCount}",
            input.ReqMsgId,
            requestedCount,
            resentCount);

        if (resentCount == requestedCount)
        {
            return null!;
        }

        return new TMsgsStateInfo { Info = new string(statuses), ReqMsgId = input.ReqMsgId };
    }
}
