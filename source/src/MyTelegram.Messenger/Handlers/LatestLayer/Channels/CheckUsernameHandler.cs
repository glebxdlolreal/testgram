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
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IChannelInputResolver? channelInputResolver = null) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestCheckUsername, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestCheckUsername obj)
    {
        long? channelId = null;
        string? currentUserName = null;
        if (obj.Channel is not TInputChannelEmpty)
        {
            channelId = channelInputResolver != null
                ? await channelInputResolver.ResolveOptionalChannelIdAsync(input, obj.Channel)
                : obj.Channel is TInputChannel ic ? ic.ChannelId : null;
            if (!channelId.HasValue)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(channelId!.Value, input.UserId);
            var channelReadModel = await channelAppService.GetAsync((long?)channelId.Value);
            channelReadModel.ThrowExceptionIfChannelDeleted();
            currentUserName = channelReadModel!.UserName;
        }

        // Checked before username format: clients probe the limit with an invalid username when opening
        // the channel type screen (including inputChannelEmpty while creating a channel).
        if (string.IsNullOrEmpty(currentUserName))
        {
            await premiumLimitGuard.EnsureCanOwnPublicChannelAsync(input.UserId);
        }

        if (string.IsNullOrEmpty(obj.Username) || !usernameHelper.IsValidUsername(obj.Username))
        {
            RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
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

        if (channelId.HasValue &&
            userNameReadModel.PeerType == PeerType.Channel &&
            userNameReadModel.PeerId == channelId.Value)
        {
            return new TBoolTrue();
        }

        return new TBoolFalse();
    }
}