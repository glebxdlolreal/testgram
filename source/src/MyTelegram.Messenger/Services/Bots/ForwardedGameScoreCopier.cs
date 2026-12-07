namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Copies the forwarding user's score from a game message to the forwarded copy when
/// <c>messages.forwardMessages</c> is called with <c>with_my_score = true</c> (<c>share_score</c>).
/// </summary>
public class ForwardedGameScoreCopier(
    IGameScoreStore gameScoreStore,
    IQueryProcessor queryProcessor) : IForwardedGameScoreCopier, ITransientDependency
{
    public async Task CopyScoreAsync(long userId, Peer fromPeer, int originalMessageId, Peer toPeer, int newMessageId,
        CancellationToken cancellationToken = default)
    {
        var candidateKeys = new List<string>
        {
            IGameScoreStore.ChatGameKey(fromPeer.PeerId, originalMessageId)
        };

        // In private chats, a bot's messages.setGameScore uses the bot's own box message id
        // (SenderMessageId on the user's inbox copy) and peer = userId.
        if (fromPeer.PeerType == PeerType.User)
        {
            var origMessage = await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(userId, originalMessageId).Value), cancellationToken);
            if (origMessage != null)
            {
                if (origMessage.SenderMessageId > 0)
                {
                    candidateKeys.Add(IGameScoreStore.ChatGameKey(userId, origMessage.SenderMessageId));
                    candidateKeys.Add(IGameScoreStore.ChatGameKey(origMessage.SenderPeerId, origMessage.SenderMessageId));
                }

                candidateKeys.Add(IGameScoreStore.ChatGameKey(userId, originalMessageId));
            }
        }

        int? userScore = null;
        foreach (var key in candidateKeys.Distinct())
        {
            var scores = await gameScoreStore.GetHighScoresAsync(key);
            var hit = scores.FirstOrDefault(s => s.UserId == userId);
            if (hit.UserId == userId && hit.Score > 0)
            {
                userScore = hit.Score;
                break;
            }
        }

        if (!userScore.HasValue)
        {
            return;
        }

        var targetKey = IGameScoreStore.ChatGameKey(toPeer.PeerId, newMessageId);
        await gameScoreStore.SetScoreAsync(targetKey, userId, userScore.Value, force: false);
    }
}
