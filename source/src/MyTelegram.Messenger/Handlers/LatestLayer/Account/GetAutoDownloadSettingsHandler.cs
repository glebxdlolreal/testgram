using MyTelegram.Messenger.Services.AccountSettings;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get media autodownload settings
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getAutoDownloadSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetAutoDownloadSettingsHandler(IUserMediaSettingsStore mediaSettingsStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetAutoDownloadSettings, MyTelegram.Schema.Account.IAutoDownloadSettings>
{
    protected override async Task<MyTelegram.Schema.Account.IAutoDownloadSettings> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetAutoDownloadSettings obj)
    {
        var doc = await mediaSettingsStore.GetAutoDownloadSettingsAsync(input.UserId);
        return new Schema.Account.TAutoDownloadSettings
        {
            Low = doc.Low.ToTl(),
            Medium = doc.Medium.ToTl(),
            High = doc.High.ToTl()
        };
    }
}
