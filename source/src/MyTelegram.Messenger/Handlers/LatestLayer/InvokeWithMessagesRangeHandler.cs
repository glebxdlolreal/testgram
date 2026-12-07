using MyTelegram.Messenger.Services;

namespace MyTelegram.Messenger.Handlers;

/// <summary>
/// Invoke with the given message range
/// <para><c>See <a href="https://corefork.telegram.org/method/invokeWithMessagesRange"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class InvokeWithMessagesRangeHandler(IHandlerHelper handlerHelper)
    : BaseObjectHandler<MyTelegram.Schema.RequestInvokeWithMessagesRange, IObject>
{
    protected override async Task<IObject> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.RequestInvokeWithMessagesRange obj)
    {
        if (obj.Query == null || obj.Range is not TMessageRange range)
        {
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
            return null!;
        }

        if (range.MinId < 0 || (range.MaxId > 0 && range.MaxId < range.MinId))
        {
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        }

        using (MessageRangeContext.Enter(new MessageRangeScope(range.MinId, range.MaxId)))
        {
            return await SubQueryExecutor.ExecuteInnerAsync(handlerHelper, input, obj.Query);
        }
    }
}
