namespace MyTelegram.Messenger.Handlers;

/// <summary>
/// Reports per-message status bytes for <c>msgs_state_req</c> using <see cref="IRpcAnswerStore"/>
/// and <see cref="IInvokeAfterMsgProcessor"/>.
/// <para><c>See <a href="https://corefork.telegram.org/mtproto/service_messages_about_messages"/></c></para>
/// </summary>
internal sealed class MsgsStateReqHandler(
    IRpcAnswerStore rpcAnswerStore,
    IInvokeAfterMsgProcessor invokeAfterMsgProcessor,
    ILogger<MsgsStateReqHandler> logger) : BaseObjectHandler<TMsgsStateReq, IObject>
{
    protected override async Task<IObject> HandleCoreAsync(IRequestInput input,
        TMsgsStateReq obj)
    {
        var msgIds = obj.MsgIds;
        var requestedCount = msgIds?.Count ?? 0;
        var statuses = new char[requestedCount];

        for (var i = 0; i < requestedCount; i++)
        {
            var msgId = msgIds![i];
            var state = await rpcAnswerStore.GetStateAsync(input.AuthKeyId, msgId);
            var inRecent = invokeAfterMsgProcessor.ExistsInRecentMessageId(msgId);
            statuses[i] = (char)MessageStateInfoHelper.ComputeStatusByte(state, inRecent, msgId, input.ReqMsgId);
        }

        var info = new string(statuses);
        logger.LogInformation(
            "Responding to msgs_state_req: reqMsgId={ReqMsgId}, requestedCount={RequestedCount}",
            input.ReqMsgId,
            requestedCount);

        return new TMsgsStateInfo { Info = info, ReqMsgId = input.ReqMsgId };
    }
}

internal static class MessageStateInfoHelper
{
    public const byte NothingKnown = 1;
    public const byte NotReceived = 2;
    public const byte NotReceivedTooHigh = 3;
    public const byte MessageReceived = 4;
    public const byte MessageAlreadyAcknowledged = 8;
    public const byte RpcProcessingOrComplete = 32;
    public const byte ContentResponseGenerated = 64;

    // Keep values below 128 because TL string fields are UTF-8 encoded in the generated schema.
    public const byte RunningStatus = MessageReceived | RpcProcessingOrComplete; // 36
    public const byte ProcessedNoCachedResponseStatus = MessageReceived | MessageAlreadyAcknowledged | RpcProcessingOrComplete; // 44
    public const byte ProcessedWithResponseStatus =
        MessageReceived | MessageAlreadyAcknowledged | RpcProcessingOrComplete | ContentResponseGenerated; // 108

    // MTProto msg_id upper 32 bits are Unix seconds; 300s window distinguishes "forgotten/too low" from "not received".
    private const long FiveMinutesMsgIdDelta = 300L << 32;

    public static byte ComputeStatusByte(RpcAnswerState state, bool existsInRecent, long targetMsgId, long currentReqMsgId)
    {
        return state switch
        {
            RpcAnswerState.Completed => ProcessedWithResponseStatus,
            RpcAnswerState.Running => RunningStatus,
            RpcAnswerState.Dropped => ProcessedNoCachedResponseStatus,
            _ when existsInRecent => ProcessedNoCachedResponseStatus,
            _ when currentReqMsgId > 0 && targetMsgId > currentReqMsgId => NotReceivedTooHigh,
            _ when currentReqMsgId > 0 && targetMsgId < currentReqMsgId - FiveMinutesMsgIdDelta => NothingKnown,
            _ => NotReceived
        };
    }

    public static string BuildProcessedWithResponseInfo(int count)
    {
        return new string((char)ProcessedWithResponseStatus, count);
    }
}
