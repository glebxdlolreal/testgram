using MyTelegram.Messenger.Services.Privacy;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get privacy settings of current account.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getPrivacy"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPrivacyHandler(
    IPrivacyService privacyService,
    IPrivacyEntitiesHelper privacyEntitiesHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetPrivacy, MyTelegram.Schema.Account.IPrivacyRules>
{
    protected override async Task<IPrivacyRules> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Account.RequestGetPrivacy obj)
    {
        var type = PrivacyMapper.ToPrivacyType(obj.Key);
        var rules = await privacyService.GetPrivacyRulesAsync(input.UserId, type);
        var (users, chats) = await privacyEntitiesHelper.LoadEntitiesAsync(input, rules);
        return new TPrivacyRules
        {
            Rules = new TVector<IPrivacyRule>(rules),
            Chats = chats,
            Users = users
        };
    }
}
