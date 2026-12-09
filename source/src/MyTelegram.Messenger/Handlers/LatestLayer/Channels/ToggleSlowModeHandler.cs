using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Toggle supergroup slow mode: if enabled, users will only be able to send one message every <code>seconds</code> seconds
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 SECONDS_INVALID Invalid duration provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.toggleSlowMode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleSlowModeHandler(
    ICommandBus commandBus,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IChannelInputResolver channelInputResolver)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestToggleSlowMode, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestToggleSlowMode obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.BanUsers);

        // Get previous value for admin log
        var channelFull = await queryProcessor.ProcessAsync(new GetChannelFullByIdQuery(channelId));
        var prevValue = channelFull?.SlowModeSeconds ?? 0;

        var command = new ToggleSlowModeCommand(ChannelId.Create(channelId), input.ToRequestInfo(), obj.Seconds, input.UserId);
        await commandBus.PublishAsync(command, CancellationToken.None);

        // Log to admin log
        await AdminLogHelper.LogToggleSlowMode(mongoDatabase, channelId, input.UserId, prevValue, obj.Seconds);

        return null !;
    }
}