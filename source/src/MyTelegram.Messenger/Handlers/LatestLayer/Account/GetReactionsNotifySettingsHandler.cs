using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get the current <a href="https://corefork.telegram.org/api/reactions#notifications-about-reactions">reaction notification settings »</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getReactionsNotifySettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetReactionsNotifySettingsHandler(
    IReactionsNotifySettingsStore reactionsNotifySettingsStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetReactionsNotifySettings, MyTelegram.Schema.IReactionsNotifySettings>
{
    protected override async Task<MyTelegram.Schema.IReactionsNotifySettings> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetReactionsNotifySettings obj)
    {
        var doc = await reactionsNotifySettingsStore.GetAsync(input.UserId);
        return doc.ToTl();
    }
}
