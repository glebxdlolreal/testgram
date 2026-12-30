using IAuthorization = MyTelegram.Schema.Auth.IAuthorization;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>See https://corefork.telegram.org/method/auth.firebasePnvSignUp</summary>
internal sealed class FirebasePnvSignUpHandler(FirebasePnvLogin login)
    : RpcResultObjectHandler<RequestFirebasePnvSignUp, IAuthorization>
{
    protected override Task<IAuthorization> HandleCoreAsync(IRequestInput input, RequestFirebasePnvSignUp obj) =>
        login.SignUpAsync(input, obj);
}
