using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Fragment;
using EventFlow.Queries;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Change or remove the username of a supergroup/channel
/// Possible errors
/// Code Type Description
/// 400 CHANNELS_ADMIN_PUBLIC_TOO_MUCH You're admin of too many public channels, make some channels private to change the username of this channel.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 USERNAME_INVALID The provided username is not valid.
/// 400 USERNAME_NOT_MODIFIED The username was not modified.
/// 400 USERNAME_OCCUPIED The provided username is already occupied.
/// 400 USERNAME_PURCHASE_AVAILABLE The specified username can be purchased on <a href="https://fragment.com/">https://fragment.com</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.updateUsername"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UpdateUsernameHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IChannelAppService channelAppService,
    IUsernameHelper usernameHelper,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IFragmentCollectibleCatalog collectibleCatalog,
    IPremiumLimitGuard premiumLimitGuard,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestUpdateUsername, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestUpdateUsername obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(channelId, input.UserId);
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();

        var newUserName = obj.Username ?? string.Empty;
        var oldUserName = channelReadModel!.UserName ?? string.Empty;
        if (string.Equals(newUserName, oldUserName, StringComparison.OrdinalIgnoreCase))
        {
            RpcErrors.RpcErrors400.UsernameNotModified.ThrowRpcError();
        }

        if (newUserName.Length > 0)
        {
            // Making a private channel public counts against channels_public_limit_default / _premium.
            if (oldUserName.Length == 0)
            {
                await premiumLimitGuard.EnsureCanOwnPublicChannelAsync(input.UserId);
            }

            if (!usernameHelper.IsValidUsername(newUserName))
            {
                RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
            }

            // A username listed on Fragment that nobody holds can only be bought there.
            if (await collectibleCatalog.IsUsernameForSaleAsync(newUserName))
            {
                RpcErrors.RpcErrors400.UsernamePurchaseAvailable.ThrowRpcError();
            }

            // Self-heal orphaned usernames still pointing to already-deleted channels,
            // and reject usernames actively held by another peer before writing admin logs.
            var normalizedNew = newUserName.ToLowerInvariant();
            var existingUserName = await queryProcessor.ProcessAsync(new GetUserNameByNameQuery(normalizedNew));
            if (existingUserName != null &&
                !(existingUserName.PeerType == PeerType.Channel && existingUserName.PeerId == channelId))
            {
                if (existingUserName.PeerType == PeerType.Channel)
                {
                    var existingOwner = await channelAppService.GetAsync((long?)existingUserName.PeerId);
                    if (existingOwner == null || existingOwner.IsDeleted)
                    {
                        await commandBus.PublishAsync(new DeleteUserNameCommand(UserNameId.Create(normalizedNew)));
                    }
                    else
                    {
                        RpcErrors.RpcErrors400.UsernameOccupied.ThrowRpcError();
                    }
                }
                else
                {
                    RpcErrors.RpcErrors400.UsernameOccupied.ThrowRpcError();
                }
            }
        }

        // Removing the username targets the aggregate of the old username instead of a shared empty aggregate.
        var userNameForId = newUserName.Length > 0 ? newUserName : oldUserName;
        var command = new UpdateUserNameCommand(
            UserNameId.Create(userNameForId.ToLowerInvariant()),
            input.ToRequestInfo(),
            channelId.ToChannelPeer(),
            newUserName,
            oldUserName);
        await commandBus.PublishAsync(command);

        // Log username change in admin log
        await AdminLogHelper.LogChangeUsername(mongoDatabase, channelId, input.UserId, oldUserName, newUserName);

        // The RPC result (TBoolTrue) is sent by ChannelDomainEventHandler after ChannelUserNameChangedEvent.
        return null!;
    }
}