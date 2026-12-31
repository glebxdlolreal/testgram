namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Fetches the message history of a user's personal channel (bot-only, Layer 225+).
/// Possible errors
/// Code Type Description
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getPersonalChannelHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetPersonalChannelHistoryHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IMessageAppService messageAppService,
    IGetHistoryConverterService getHistoryConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetPersonalChannelHistory, MyTelegram.Schema.Messages.IMessages>
{
    private const int MaxHistoryLimit = 100;

    protected override async Task<MyTelegram.Schema.Messages.IMessages> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetPersonalChannelHistory obj)
    {
        if (!peerHelper.IsBotUser(input.UserId))
        {
            ProfileRpcErrors.UserBotRequired.ThrowRpcError();
        }

        if (obj.UserId is TInputUserEmpty)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (obj.UserId is TInputUser)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.UserId);
        }

        var targetPeer = peerHelper.GetPeer(obj.UserId, input.UserId);
        var userReadModel = await userAppService.GetAsync(targetPeer.PeerId);
        if (userReadModel == null || userReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (!userReadModel!.PersonalChannelId.HasValue)
        {
            return EmptyChannelMessages();
        }

        var channelId = userReadModel.PersonalChannelId.Value;
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        var hasPublicUsername = channelReadModel != null &&
                                (!string.IsNullOrEmpty(channelReadModel.UserName) ||
                                 (channelReadModel.Usernames != null &&
                                  channelReadModel.Usernames.Any(u => u.Active && !string.IsNullOrEmpty(u.Username))));
        if (channelReadModel == null || channelReadModel.IsDeleted || !channelReadModel.Broadcast || !hasPublicUsername)
        {
            return EmptyChannelMessages();
        }

        var limit = obj.Limit is <= 0 or > MaxHistoryLimit ? MaxHistoryLimit : obj.Limit;
        var historyOutput = await messageAppService.GetHistoryAsync(new GetHistoryInput
        {
            OwnerPeerId = channelId,
            SelfUserId = input.UserId,
            Limit = limit,
            MaxId = obj.MaxId,
            MinId = obj.MinId,
            Peer = new Peer(PeerType.Channel, channelId),
            ChannelHistoryMinId = 0
        });

        var hash = VectorHashHelper.ComputeHash(historyOutput.MessageList.Select(m => (long)m.MessageId));
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TMessagesNotModified { Count = historyOutput.MessageList.Count };
        }

        return await getHistoryConverterService.ToMessagesResponseAsync(input, historyOutput);
    }

    private static TChannelMessages EmptyChannelMessages() => new()
    {
        Chats = new TVector<IChat>(),
        Messages = new TVector<IMessage>(),
        Users = new TVector<IUser>(),
        Topics = new TVector<IForumTopic>()
    };
}
