using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Hide or display the participants list in a <a href="https://corefork.telegram.org/api/channel">supergroup</a>.The supergroup must have at least <code>hidden_members_group_size_min</code> participants in order to use this method, as specified by the <a href="https://corefork.telegram.org/api/config#client-configuration">client configuration parameters »</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 PARTICIPANTS_TOO_FEW Not enough participants.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.toggleParticipantsHidden"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleParticipantsHiddenHandler(
    ICommandBus commandBus,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IChannelAppService channelAppService,
    IAppConfigHelper appConfigHelper,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<RequestToggleParticipantsHidden, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestToggleParticipantsHidden obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.ChangeInfo, RpcErrors.RpcErrors403.ChatAdminRequired);

        // Hiding needs at least hidden_members_group_size_min members, the same limit the client
        // configuration advertises; Telegram refuses smaller ones with PARTICIPANTS_TOO_FEW.
        var channel = await channelAppService.GetAsync(channelId);
        if (obj.Enabled && (channel.ParticipantsCount ?? 0) < appConfigHelper.GetInt32Value("hidden_members_group_size_min", 100))
        {
            RpcErrors.RpcErrors400.ParticipantsTooFew.ThrowRpcError();
        }

        var command = new ToggleParticipantsHiddenCommand(ChannelId.Create(channelId), input.ToRequestInfo(), obj.Enabled);
        await commandBus.PublishAsync(command);
        return null !;
    }
}