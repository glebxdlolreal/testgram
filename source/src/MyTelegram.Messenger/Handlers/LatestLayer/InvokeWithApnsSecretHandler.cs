using MyTelegram.Messenger.Services.Push;

namespace MyTelegram.Messenger.Handlers;
/// <summary>
/// Official clients only, invoke with Apple push verification.
/// <para><c>See <a href="https://corefork.telegram.org/method/invokeWithApnsSecret"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class InvokeWithApnsSecretHandler(IHandlerHelper handlers, ApnsVerification verification)
    : BaseObjectHandler<RequestInvokeWithApnsSecret, IObject>
{
    protected override Task<IObject> HandleCoreAsync(IRequestInput input, RequestInvokeWithApnsSecret obj) =>
        verification.ExecuteAsync(input, obj, () => SubQueryExecutor.ExecuteInnerAsync(handlers, input, obj.Query));
}
