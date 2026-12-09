using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Fragment;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Check if a username is free and can be assigned to a channel/supergroup
/// Possible errors
/// Code Type Description
/// 400 CHANNELS_ADMIN_PUBLIC_TOO_MUCH You're admin of too many public channels, make some channels private to change the username of this channel.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 USERNAME_INVALID The provided username is not valid.
/// 400 USERNAME_OCCUPIED The provided username is already occupied.
/// 400 USERNAME_PURCHASE_AVAILABLE The specified username can be purchased on <a href="https://fragment.com/">https://fragment.com</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.checkUsername"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CheckUsernameHandler(
    IQueryProcessor queryProcessor,
    IUsernameHelper usernameHelper,
    IFragmentCollectibleCatalog collectibleCatalog,
    IChannelAppService channelAppService,
    IPremiumLimitGuard premiumLimitGuard,
    IChannelInputResolver? channelInputResolver = null) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestCheckUsername, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestCheckUsername obj)
    {
        if (!string.IsNullOrEmpty(obj.Username))
        {
            if (!usernameHelper.IsValidUsername(obj.Username))
            {
                RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
            }
        }

        // Clients check here before offering a public link (inputChannelEmpty while creating a channel),
        // and show the "too many public links" screen on CHANNELS_ADMIN_PUBLIC_TOO_MUCH.
        long? channelId = channelInputResolver != null
            ? await channelInputResolver.ResolveOptionalChannelIdAsync(input, obj.Channel)
            : obj.Channel is TInputChannel ic ? ic.ChannelId : null;
        var currentUserName = channelId.HasValue
            ? (await channelAppService.GetAsync(channelId.Value))?.UserName
            : null;
        if (string.IsNullOrEmpty(currentUserName))
        {
            await premiumLimitGuard.EnsureCanOwnPublicChannelAsync(input.UserId);
        }

        var userNameReadModel = await queryProcessor.ProcessAsync(new GetUserNameByNameQuery(obj.Username.ToLower()));
        if (userNameReadModel == null)
        {
            if (await collectibleCatalog.IsUsernameForSaleAsync(obj.Username))
            {
                RpcErrors.RpcErrors400.UsernamePurchaseAvailable.ThrowRpcError();
            }

            return new TBoolTrue();
        }

        return new TBoolFalse();
    }
}