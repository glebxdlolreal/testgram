namespace MyTelegram;

/// <summary>
/// Carries the forwarding user's game high score onto a forwarded game message when
/// <c>messages.forwardMessages</c> is invoked with <c>with_my_score = true</c> (the HTML5 game
/// <c>share_score</c> web event).
/// See https://corefork.telegram.org/api/web-events#share-score
/// </summary>
public interface IForwardedGameScoreCopier
{
    Task CopyScoreAsync(long userId, Peer fromPeer, int originalMessageId, Peer toPeer, int newMessageId,
        CancellationToken cancellationToken = default);
}
