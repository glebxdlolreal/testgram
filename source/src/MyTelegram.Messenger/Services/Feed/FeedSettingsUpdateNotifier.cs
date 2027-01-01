using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Feed;

public interface IFeedSettingsUpdateNotifier
{
    Task NotifyAsync(long userId, TFeedSettings settings, long? excludeAuthKeyId);
}

internal sealed class FeedSettingsUpdateNotifier(IObjectMessageSender sender) : IFeedSettingsUpdateNotifier, ITransientDependency
{
    public Task NotifyAsync(long userId, TFeedSettings settings, long? excludeAuthKeyId)
    {
        var updates = new TUpdates
        {
            Updates = [new TUpdateForYouSettings { Settings = settings }],
            Users = [],
            Chats = [],
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Seq = 0
        };
        return sender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), updates,
            excludeAuthKeyId: excludeAuthKeyId);
    }
}
