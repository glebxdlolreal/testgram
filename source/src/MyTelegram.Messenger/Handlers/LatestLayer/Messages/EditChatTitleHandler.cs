using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Changes chat name and sends a service message on it.
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 CHAT_TITLE_EMPTY No chat title provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editChatTitle"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditChatTitleHandler(
    ICommandBus commandBus,
    IRandomHelper randomHelper,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditChatTitle, MyTelegram.Schema.IUpdates>
{
    private const int MaxTitleLength = 128;

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestEditChatTitle obj)
    {
        if (obj.ChatId <= 0)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.Title))
        {
            RpcErrors.RpcErrors400.ChatTitleEmpty.ThrowRpcError();
        }

        if (obj.Title.Length > MaxTitleLength)
        {
            RpcErrors.RpcErrors400.TitleInvalid.ThrowRpcError();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)obj.ChatId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(
            obj.ChatId,
            input.UserId,
            adminRights => adminRights.ChangeInfo,
            RpcErrors.RpcErrors400.ChatAdminRequired);

        if (string.Equals(channelReadModel!.Title, obj.Title, StringComparison.Ordinal))
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        await AdminLogHelper.LogChangeTitle(
            mongoDatabase,
            obj.ChatId,
            input.UserId,
            channelReadModel.Title ?? string.Empty,
            obj.Title);

        var command = new EditChannelTitleCommand(
            ChannelId.Create(obj.ChatId),
            input.ToRequestInfo(),
            obj.Title,
            new TMessageActionChatEditTitle { Title = obj.Title },
            randomHelper.NextInt64());
        await commandBus.PublishAsync(command, CancellationToken.None);

        return null!;
    }
}
