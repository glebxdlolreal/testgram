using MyTelegram.Messenger.Services.AccountSettings;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Clear all peer-specific autosave settings.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.deleteAutoSaveExceptions"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteAutoSaveExceptionsHandler(
    IUserMediaSettingsStore mediaSettingsStore,
    IObjectMessageSender? objectMessageSender = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestDeleteAutoSaveExceptions, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestDeleteAutoSaveExceptions obj)
    {
        await mediaSettingsStore.DeleteAutoSaveExceptionsAsync(input.UserId);

        if (objectMessageSender != null)
        {
            var updates = new TUpdates
            {
                Updates = [new TUpdateAutoSaveSettings()],
                Users = [],
                Chats = [],
                Date = CurrentDate,
                Seq = 0
            };
            await objectMessageSender.PushMessageToPeerAsync(
                input.UserId.ToUserPeer(),
                updates,
                excludeAuthKeyId: input.PermAuthKeyId);
        }

        return new TBoolTrue();
    }
}
