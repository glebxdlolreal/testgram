using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>See https://corefork.telegram.org/method/auth.initFirebasePnvLogin</summary>
internal sealed class InitFirebasePnvLoginHandler(FirebasePnvLogin login)
    : RpcResultObjectHandler<RequestInitFirebasePnvLogin, IFirebasePnvIntent>
{
    protected override Task<IFirebasePnvIntent> HandleCoreAsync(IRequestInput input, RequestInitFirebasePnvLogin obj) =>
        login.InitAsync(input, obj);
}
