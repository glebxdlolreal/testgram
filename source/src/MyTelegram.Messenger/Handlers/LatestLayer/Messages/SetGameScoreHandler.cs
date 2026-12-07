using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Use this method to set the score of the specified user in a game sent as a normal message (bots only).
/// Possible errors
/// Code Type Description
/// 400 BOT_SCORE_NOT_MODIFIED The score wasn't modified.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 SCORE_INVALID The specified game score is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setGameScore"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SetGameScoreHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IGameScoreStore gameScoreStore,
    IEventBus eventBus) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSetGameScore, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSetGameScore obj)
    {
        var botReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (botReadModel == null || !botReadModel.Bot)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (obj.Score < 0)
        {
            RpcErrors.RpcErrors400.ScoreInvalid.ThrowRpcError();
        }

        if (obj.UserId is not TInputUser inputUser)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            return null!;
        }

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var messageReadModel =
            await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(ownerPeerId, obj.Id).Value));
        if (messageReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var gameKey = IGameScoreStore.ChatGameKey(peer.PeerId, obj.Id);
        var changed = await gameScoreStore.SetScoreAsync(gameKey, inputUser.UserId, obj.Score, obj.Force);
        if (!changed)
        {
            RpcErrors.RpcErrors400.BotScoreNotModified.ThrowRpcError();
        }

        if (obj.EditMessage)
        {
            var gameId = (messageReadModel!.Media2 as TMessageMediaGame)?.Game?.Id ?? 0;
            var action = new TMessageActionGameScore
            {
                GameId = gameId,
                Score = obj.Score
            };

            await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
                input.UserId,
                input.PermAuthKeyId,
                input.Layer,
                peer,
                string.Empty,
                Random.Shared.NextInt64(),
                SendMessageType.MessageService,
                MessageType.Text,
                MessageActionBytes: action.ToBytes()));
        }

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = CurrentDate,
            Seq = 0
        };
    }
}
