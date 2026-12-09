namespace MyTelegram.Services.Services;

public enum RpcAnswerState : byte
{
    Unknown = 0,
    Running = 1,
    Completed = 2,
    Dropped = 3
}

public sealed record RpcAnswerEntry(
    RpcAnswerState State,
    long ResponseMsgId,
    int SeqNo,
    byte[]? PayloadBytes);

public sealed record RpcDropAnswerResult(
    RpcAnswerState PreviousState,
    long ResponseMsgId,
    int SeqNo,
    int BytesLength);

/// <summary>
/// Tracks in-flight and recently completed RPC responses across CommandServer and QueryServer
/// (backed by Redis with in-memory fallback) to serve <c>rpc_drop_answer</c>,
/// <c>msg_resend_req</c>, and <c>msgs_state_req</c>.
/// </summary>
public interface IRpcAnswerStore
{
    Task MarkRunningAsync(long authKeyId, long reqMsgId);

    /// <summary>
    /// Records a completed serialized RPC answer. Returns <c>false</c> if the request was already
    /// dropped via <c>rpc_drop_answer</c> while running.
    /// </summary>
    Task<bool> SaveAnswerAsync(long authKeyId, long reqMsgId, long responseMsgId, int seqNo, ReadOnlyMemory<byte> serializedPayload);

    Task<RpcDropAnswerResult> TryDropAsync(long authKeyId, long reqMsgId);

    Task<RpcAnswerEntry?> TryGetAsync(long authKeyId, long reqMsgId);

    Task<RpcAnswerState> GetStateAsync(long authKeyId, long reqMsgId);
}
