using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Set global privacy settings
/// <para><c>See <a href="https://corefork.telegram.org/method/account.setGlobalPrivacySettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetGlobalPrivacySettingsHandler(
    ICommandBus commandBus,
    IUserAppService? userAppService = null,
    IEventBus? eventBus = null,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSetGlobalPrivacySettings, MyTelegram.Schema.IGlobalPrivacySettings>
{
    protected override async Task<IGlobalPrivacySettings> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSetGlobalPrivacySettings obj)
    {
        if (obj.Settings.NoncontactPeersPaidStars.HasValue)
        {
            var paidStars = obj.Settings.NoncontactPeersPaidStars.Value;
            if (paidStars < 0)
            {
                RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
            }

            if (paidStars > 0)
            {
                if (appConfigHelper != null && !appConfigHelper.GetBoolValue("stars_paid_messages_available", true))
                {
                    RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
                }

                var maxPaidStars = appConfigHelper?.GetInt64Value("stars_paid_message_amount_max", 10000) ?? 10000;
                if (paidStars > maxPaidStars)
                {
                    RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
                }
            }
        }

        var d = obj.Settings.DisallowedGifts as TDisallowedGiftsSettings;
        var command = new UpdateGlobalPrivacySettingsCommand(
            UserId.Create(input.UserId),
            input.ToRequestInfo(),
            new GlobalPrivacySettings(
                obj.Settings.ArchiveAndMuteNewNoncontactPeers,
                obj.Settings.KeepArchivedUnmuted,
                obj.Settings.KeepArchivedFolders,
                obj.Settings.HideReadMarks,
                obj.Settings.NewNoncontactPeersRequirePremium,
                obj.Settings.NoncontactPeersPaidStars,
                d?.DisallowUnlimitedStargifts ?? false,
                d?.DisallowLimitedStargifts ?? false,
                d?.DisallowUniqueStargifts ?? false,
                d?.DisallowPremiumGifts ?? false,
                d?.DisallowStargiftsFromChannels ?? false,
                obj.Settings.DisplayGiftsButton));
        await commandBus.PublishAsync(command);

        userAppService?.InvalidateCache(input.UserId);
        if (eventBus != null)
        {
            await eventBus.PublishAsync(new UserCacheInvalidatedEvent(input.UserId));
        }

        return new TGlobalPrivacySettings
        {
            ArchiveAndMuteNewNoncontactPeers = obj.Settings.ArchiveAndMuteNewNoncontactPeers,
            HideReadMarks = obj.Settings.HideReadMarks,
            KeepArchivedFolders = obj.Settings.KeepArchivedFolders,
            KeepArchivedUnmuted = obj.Settings.KeepArchivedUnmuted,
            NewNoncontactPeersRequirePremium = obj.Settings.NewNoncontactPeersRequirePremium,
            NoncontactPeersPaidStars = obj.Settings.NoncontactPeersPaidStars,
            DisallowedGifts = obj.Settings.DisallowedGifts,
            DisplayGiftsButton = obj.Settings.DisplayGiftsButton,
        };
    }
}
