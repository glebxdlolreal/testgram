namespace MyTelegram.Domain;

public abstract class RequestCommand2<TAggregate, TIdentity, TExecutionResult>(
    TIdentity aggregateId,
    RequestInfo requestInfo) : DistinctCommand<TAggregate, TIdentity, TExecutionResult>(aggregateId), IHasRequestInfo
    where TIdentity : IIdentity
    where TAggregate : IAggregateRoot<TIdentity>
    where TExecutionResult : IExecutionResult
{
    private readonly Guid _detachedId = requestInfo.RequestId != Guid.Empty ? requestInfo.RequestId : Guid.NewGuid();

    public RequestInfo RequestInfo { get; } = requestInfo;

    protected override IEnumerable<byte[]> GetSourceIdComponents()
    {
        yield return System.Text.Encoding.UTF8.GetBytes(GetType().Name);
        if (RequestInfo.ReqMsgId != 0)
        {
            yield return BitConverter.GetBytes(RequestInfo.ReqMsgId);
        }
        else
        {
            // Detached/internal follow-up commands set ReqMsgId = 0 to suppress sending a second RPC reply;
            // hashing ReqMsgId = 0 alone caused every second detached command on the same aggregate to fail
            // with EventFlow DuplicateOperationException.
            yield return _detachedId.ToByteArray();
        }
    }
}