using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get web <a href="https://corefork.telegram.org/widgets/login">login widget</a> authorizations
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getWebAuthorizations"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetWebAuthorizationsHandler(
    IWebAuthorizationStore webAuthorizationStore,
    IUserAppService userAppService,
    IPhotoAppService photoAppService,
    IUserConverterService userConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetWebAuthorizations, MyTelegram.Schema.Account.IWebAuthorizations>
{
    protected override async Task<MyTelegram.Schema.Account.IWebAuthorizations> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetWebAuthorizations obj)
    {
        var docs = await webAuthorizationStore.GetByUserIdAsync(input.UserId);
        var authorizations = docs.Select(IWebAuthorization (d) => new TWebAuthorization
        {
            Hash = d.Hash,
            BotId = d.BotId,
            Domain = d.Domain,
            Browser = d.Browser,
            Platform = d.Platform,
            DateCreated = d.DateCreated,
            DateActive = d.DateActive,
            Ip = d.Ip,
            Region = d.Region
        }).ToList();

        var botIds = docs.Select(d => d.BotId).Where(id => id > 0).Distinct().ToList();
        var users = new TVector<IUser>();
        if (botIds.Count > 0)
        {
            var botModels = await userAppService.GetListAsync(botIds);
            var photos = await photoAppService.GetPhotosAsync(botModels);
            var tlUsers = await userConverterService.ToUserListAsync(input, botModels, photos, layer: input.Layer);
            foreach (var u in tlUsers) users.Add(u);
        }

        return new TWebAuthorizations
        {
            Authorizations = new TVector<IWebAuthorization>(authorizations),
            Users = users
        };
    }
}
