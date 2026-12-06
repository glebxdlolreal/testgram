using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;
/// <summary>
/// Disable or re-enable Telegram ads for the current <a href="https://corefork.telegram.org/api/premium">Premium</a> account.Useful for business owners that may want to launch and view their own Telegram ads via the <a href="https://ads.telegram.org/">Telegram ad platform »</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.toggleSponsoredMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// Layer 223: account.toggleSponsoredMessages#b9d9a38d enabled:Bool = Bool;
/// </remarks>
internal sealed class ToggleSponsoredMessagesHandler(
    IUserAppService userAppService,
    ISponsoredMessagesService sponsoredMessagesService,
    ILogger<ToggleSponsoredMessagesHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestToggleSponsoredMessages, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestToggleSponsoredMessages obj)
    {
        var user = await userAppService.GetAsync(input.UserId);
        if (user == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (!user!.Premium)
        {
            RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
        }

        await sponsoredMessagesService.SetSponsoredEnabledForUserAsync(input.UserId, obj.Enabled);

        logger.LogInformation("Sponsored messages toggled: UserId={UserId}, Enabled={Enabled}",
            input.UserId, obj.Enabled);

        return new TBoolTrue();
    }
}