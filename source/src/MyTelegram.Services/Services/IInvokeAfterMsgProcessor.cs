using MyTelegram.Schema;

namespace MyTelegram.Services.Services;

public interface IInvokeAfterMsgProcessor
{
    void AddToRecentMessageIdList(long messageId);

    void Enqueue(long reqMsgId,
        IRequestInput input,
        IObject query);

    void EnqueueAfterMsgs(IReadOnlyList<long> dependencyMsgIds,
        IRequestInput input,
        IObject query);

    bool ExistsInRecentMessageId(long messageId);
    Task HandleAsync(long reqMsgId);

    Task<IObject> HandleAsync(IRequestInput input,
        IObject query);

    ValueTask AddCompletedReqMsgIdAsync(long reqMsgId);
    Task ProcessAsync(CancellationToken cancellationToken = default);
}