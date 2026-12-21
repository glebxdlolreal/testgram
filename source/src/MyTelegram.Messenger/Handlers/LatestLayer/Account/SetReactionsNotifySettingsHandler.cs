using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Change the <a href="https://corefork.telegram.org/api/reactions#notifications-about-reactions">reaction notification settings »</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.setReactionsNotifySettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetReactionsNotifySettingsHandler(
    IReactionsNotifySettingsStore reactionsNotifySettingsStore,
    IObjectMessageSender objectMessageSender,
    ILogger<SetReactionsNotifySettingsHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSetReactionsNotifySettings, MyTelegram.Schema.IReactionsNotifySettings>
{
    protected override async Task<MyTelegram.Schema.IReactionsNotifySettings> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSetReactionsNotifySettings obj)
    {
        if (obj.Settings is not TReactionsNotifySettings settings)
        {
            RpcErrors.RpcErrors400.SettingsInvalid.ThrowRpcError();
            return null!;
        }

        // Older clients cannot express this preference, not even to disable it.
        if (input.Layer is > 0 and < 224)
            settings.PollVotesNotifyFrom = (await reactionsNotifySettingsStore.GetAsync(input.UserId)).ToTl().PollVotesNotifyFrom;
        var saved = await reactionsNotifySettingsStore.SaveAsync(input.UserId, settings);
        var result = saved.ToTl();

        // Notify other active sessions to refresh account settings.
        var updates = new TUpdates
        {
            Updates = [new TUpdateConfig()],
            Users = [],
            Chats = [],
            Date = CurrentDate,
            Seq = 0
        };
        await objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);

        logger.LogInformation("Reactions notify settings updated: UserId={UserId}, ShowPreviews={ShowPreviews}",
            input.UserId, result.ShowPreviews);

        return result;
    }
}
