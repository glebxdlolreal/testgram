using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Impl;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Enable/disable message signatures in channels
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.toggleSignatures"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleSignaturesHandler(
    ICommandBus commandBus,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IChannelInputResolver channelInputResolver) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestToggleSignatures, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestToggleSignatures obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        // Any admin with the change_info right can toggle signatures (also validated by ChannelAggregate)
        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.ChangeInfo);
        var profilesEnabled = obj.SignaturesEnabled && obj.ProfilesEnabled;
        await commandBus.PublishAsync(new ToggleSignatureCommand(ChannelId.Create(channelId), input.ToRequestInfo(), obj.SignaturesEnabled, profilesEnabled));

        // Log to admin log. Signatures and author profiles are two separate settings toggled by the
        // same method, and the client renders them as two distinct entries.
        await AdminLogHelper.LogToggleSignatures(mongoDatabase, channelId, input.UserId, obj.SignaturesEnabled);
        await AdminLogHelper.LogToggleSignatureProfiles(mongoDatabase, channelId, input.UserId, profilesEnabled);

        return null !;
    }
}