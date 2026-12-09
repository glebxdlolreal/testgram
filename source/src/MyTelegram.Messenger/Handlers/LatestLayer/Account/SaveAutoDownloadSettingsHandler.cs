using MyTelegram.Messenger.Services.AccountSettings;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Change media autodownload settings
/// <para><c>See <a href="https://corefork.telegram.org/method/account.saveAutoDownloadSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SaveAutoDownloadSettingsHandler(
    IUserMediaSettingsStore mediaSettingsStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSaveAutoDownloadSettings, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSaveAutoDownloadSettings obj)
    {
        if (obj.Settings == null)
        {
            RpcErrors.RpcErrors400.SettingsInvalid.ThrowRpcError();
        }

        await mediaSettingsStore.SaveAutoDownloadSettingsAsync(input.UserId, obj.Low, obj.High, obj.Settings!);
        return new TBoolTrue();
    }
}
