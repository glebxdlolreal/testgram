using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Set sensitive content settings (for viewing or hiding NSFW content)
/// Possible errors
/// Code Type Description
/// 403 SENSITIVE_CHANGE_FORBIDDEN You can't change your sensitive content settings.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.setContentSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetContentSettingsHandler(
    IUserAppService userAppService,
    ICommandBus commandBus,
    IEventBus eventBus)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSetContentSettings, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSetContentSettings obj)
    {
        var user = await userAppService.GetAsync((long?)input.UserId);
        if (user == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (!user!.SensitiveCanChange)
        {
            RpcErrors.RpcErrors403.SensitiveChangeForbidden.ThrowRpcError();
        }

        await commandBus.PublishAsync(new UpdateUserSensitiveEnabledCommand(
            UserId.Create(input.UserId),
            input.ToRequestInfo(),
            obj.SensitiveEnabled));

        userAppService.InvalidateCache(input.UserId);
        await eventBus.PublishAsync(new UserCacheInvalidatedEvent(input.UserId));

        return new TBoolTrue();
    }
}
