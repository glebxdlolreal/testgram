using IAuthorization = MyTelegram.Schema.Auth.IAuthorization;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>See https://corefork.telegram.org/method/auth.finishFirebasePnvLogin</summary>
internal sealed class FinishFirebasePnvLoginHandler(FirebasePnvLogin login)
    : RpcResultObjectHandler<RequestFinishFirebasePnvLogin, IAuthorization>
{
    protected override Task<IAuthorization> HandleCoreAsync(IRequestInput input, RequestFinishFirebasePnvLogin obj) =>
        login.FinishAsync(input, obj);
}
