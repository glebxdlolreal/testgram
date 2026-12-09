namespace MyTelegram.Messenger.Handlers;

/// <summary>
/// Drops the answer for a previous RPC query.
/// <para><c>See <a href="https://corefork.telegram.org/method/rpc_drop_answer"/></c></para>
/// </summary>
internal sealed class RpcDropAnswerHandler(IRpcAnswerStore rpcAnswerStore)
    : RpcResultObjectHandler<RequestRpcDropAnswer, IRpcDropAnswer>
{
    protected override async Task<IRpcDropAnswer> HandleCoreAsync(IRequestInput input,
        RequestRpcDropAnswer obj)
    {
        var result = await rpcAnswerStore.TryDropAsync(input.AuthKeyId, obj.ReqMsgId);
        return result.PreviousState switch
        {
            RpcAnswerState.Running => new TRpcAnswerDroppedRunning(),
            RpcAnswerState.Completed => new TRpcAnswerDropped
            {
                MsgId = result.ResponseMsgId,
                SeqNo = result.SeqNo,
                Bytes = result.BytesLength
            },
            _ => new TRpcAnswerUnknown()
        };
    }
}
