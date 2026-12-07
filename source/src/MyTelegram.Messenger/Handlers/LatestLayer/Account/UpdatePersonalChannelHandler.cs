namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Associate (or remove) a personal <a href="https://corefork.telegram.org/api/channel">channel »</a>,
/// that will be listed on our personal <a href="https://corefork.telegram.org/api/profile#personal-channel">profile page »</a>.
/// Changing it will emit an <a href="https://corefork.telegram.org/constructor/updateUser">updateUser</a> update.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 PUBLIC_BROADCAST_EXPECTED A public broadcast channel is expected.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.updatePersonalChannel"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UpdatePersonalChannelHandler(
    ICommandBus commandBus,
    IChannelAppService channelAppService,
    IAccessHashHelper2 accessHashHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestUpdatePersonalChannel, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Account.RequestUpdatePersonalChannel obj)
    {
        long? personalChannelId = null;
        switch (obj.Channel)
        {
            case TInputChannel inputChannel:
                await accessHashHelper.CheckAccessHashAsync(input, inputChannel);
                var channelReadModel = await channelAppService.GetAsync((long?)inputChannel.ChannelId);
                if (channelReadModel == null || channelReadModel.IsDeleted)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                if (channelReadModel!.CreatorId != input.UserId)
                {
                    RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
                }

                // Per https://schema.jppgr.am/api/errors/method?name=account.updatePersonalChannel and
                // TDLib ChatManager::is_suitable_created_public_channel(ForPersonalDialog):
                // only a public broadcast channel (with an active username) can be set as personal channel.
                var hasPublicUsername = !string.IsNullOrEmpty(channelReadModel.UserName) ||
                                        (channelReadModel.Usernames != null &&
                                         channelReadModel.Usernames.Any(u => u.Active && !string.IsNullOrEmpty(u.Username)));
                if (!channelReadModel.Broadcast || !hasPublicUsername)
                {
                    ProfileRpcErrors.PublicBroadcastExpected.ThrowRpcError();
                }

                personalChannelId = inputChannel.ChannelId;
                break;

            case TInputChannelEmpty:
            case null:
                personalChannelId = null;
                break;

            default:
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                break;
        }

        var command = new UpdatePersonalChannelCommand(UserId.Create(input.UserId), input.ToRequestInfo(), personalChannelId);
        await commandBus.PublishAsync(command);
        return new TBoolTrue();
    }
}
