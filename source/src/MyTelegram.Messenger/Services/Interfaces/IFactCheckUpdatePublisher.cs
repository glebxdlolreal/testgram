namespace MyTelegram.Messenger.Services.Interfaces;

/// <summary>
/// Allocates channel PTS, persists durable <c>updateEditChannelMessage</c> updates for
/// <c>updates.getChannelDifference</c>, pushes live updates to channel subscribers (and any linked
/// discussion group auto-forward), and returns the caller's <see cref="IUpdates"/> response.
/// </summary>
public interface IFactCheckUpdatePublisher
{
    Task<IUpdates> PublishChannelFactCheckUpdateAsync(
        IRequestInput input,
        IChannelReadModel channel,
        IMessageReadModel messageReadModel,
        IFactCheck? factCheck,
        int date,
        CancellationToken cancellationToken = default);
}
