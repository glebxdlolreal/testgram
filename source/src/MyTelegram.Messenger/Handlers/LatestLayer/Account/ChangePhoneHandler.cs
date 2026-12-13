using MyTelegram.Messenger.Services.AccountDeletion;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Change the phone number of the current account.
/// Possible errors
/// 420 FLOOD_WAIT_X The number is temporarily reserved after account deletion.
/// Code Type Description
/// 406 FRESH_CHANGE_PHONE_FORBIDDEN You can't change phone number right after logging in, please wait at least 24 hours.
/// 400 PHONE_CODE_EMPTY phone_code is missing.
/// 400 PHONE_CODE_EXPIRED The phone code you provided has expired.
/// 400 PHONE_CODE_INVALID The provided phone code is invalid.
/// 400 PHONE_NUMBER_INVALID The phone number is invalid.
/// 400 PHONE_NUMBER_OCCUPIED The phone number is already in use.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.changePhone"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ChangePhoneHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IUserConverterService userConverterService,
    ICacheManager<UserCacheItem> userCacheManager,
    IEventBus eventBus,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender,
    IRegistrationCooldown cooldown,
    ISessionFreshnessChecker? freshnessChecker = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestChangePhone, MyTelegram.Schema.IUser>
{
    protected override async Task<MyTelegram.Schema.IUser> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestChangePhone obj)
    {
        if (freshnessChecker != null)
        {
            await freshnessChecker.EnsureFreshForChangePhoneAsync(input);
        }

        var phoneNumber = obj.PhoneNumber.ToPhoneNumber();
        if (!long.TryParse(phoneNumber, out _))
        {
            RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.PhoneCode))
        {
            RpcErrors.RpcErrors400.PhoneCodeEmpty.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.PhoneCodeHash))
        {
            RpcErrors.RpcErrors400.PhoneCodeHashEmpty.ThrowRpcError();
        }

        var existing = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(phoneNumber));
        if (existing != null && existing.IsDeleted != true && existing.UserId != input.UserId)
        {
            RpcErrors.RpcErrors400.PhoneNumberOccupied.ThrowRpcError();
        }

        var appCode = await queryProcessor.ProcessAsync(new GetLatestAppCodeQuery(phoneNumber, obj.PhoneCodeHash));
        if (appCode == null || appCode.Expire < DateTime.UtcNow.ToTimestamp() || appCode.Canceled)
        {
            RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
        }

        if (!string.Equals(appCode!.Code, obj.PhoneCode, StringComparison.OrdinalIgnoreCase))
        {
            RpcErrors.RpcErrors400.PhoneCodeInvalid.ThrowRpcError();
        }

        await cooldown.EnsureAvailableAsync(phoneNumber);

        // Consume the AppCode immediately so it cannot be replayed.
        await commandBus.PublishAsync(new CancelCodeCommand(
            AppCodeId.Create(phoneNumber, obj.PhoneCodeHash),
            input.ToRequestInfo() with { ReqMsgId = DateTime.UtcNow.Ticks, RequestId = Guid.NewGuid() },
            phoneNumber,
            obj.PhoneCodeHash), default);

        var currentUser = await userAppService.GetAsync(input.UserId);
        var oldPhone = currentUser?.PhoneNumber;

        await commandBus.PublishAsync(new ChangePhoneNumberCommand(UserId.Create(input.UserId), phoneNumber), default);

        userAppService.InvalidateCache(input.UserId);
        await eventBus.PublishAsync(new UserCacheInvalidatedEvent(input.UserId));

        if (!string.IsNullOrEmpty(oldPhone) && !string.Equals(oldPhone, phoneNumber, StringComparison.Ordinal))
        {
            await userCacheManager.RemoveAsync(UserCacheItem.GetCacheKey(oldPhone));
        }

        await userCacheManager.SetAsync(
            UserCacheItem.GetCacheKey(phoneNumber),
            new UserCacheItem { UserId = input.UserId });

        // Notify caller's other sessions and contacts allowed to see the phone number.
        var phoneUpdate = new TUpdateShort
        {
            Update = new TUpdateUserPhone { UserId = input.UserId, Phone = phoneNumber },
            Date = CurrentDate
        };
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            phoneUpdate,
            excludeAuthKeyId: input.PermAuthKeyId);

        // phone_country_iso2 in help.getAppConfig is derived from the user's phone number; when the
        // country code changes, push updateConfig to all sessions so clients refresh appConfig.
        if (!string.Equals(PhoneCountryResolver.ResolveIso2(oldPhone), PhoneCountryResolver.ResolveIso2(phoneNumber), StringComparison.Ordinal))
        {
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                new TUpdates
                {
                    Updates = new TVector<IUpdate>(new TUpdateConfig()),
                    Users = [],
                    Chats = [],
                    Date = CurrentDate,
                    Seq = 0
                });
        }

        var contactOwnerIds = await queryProcessor.ProcessAsync(
            new GetContactSelfUserIdListByTargetUserIdQuery(input.UserId));
        foreach (var contactOwnerId in contactOwnerIds.Where(id => id != input.UserId).Distinct())
        {
            if (await peerSettingsService.IsPhoneVisibleToAsync(input.UserId, contactOwnerId))
            {
                await objectMessageSender.PushMessageToPeerAsync(
                    new Peer(PeerType.User, contactOwnerId),
                    phoneUpdate);
            }
        }

        var updatedUser = await userAppService.GetAsync(input.UserId);
        return userConverterService.ToUser(input, updatedUser!);
    }
}
