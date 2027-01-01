namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

using MyTelegram.Messenger.Services.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.setSelectedTab" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class SetSelectedTabHandler(IFeedSettingsStore store, IFeedSettingsUpdateNotifier notifier) : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestSetSelectedTab, MyTelegram.Schema.IFeedSettings>
{
    protected override async Task<MyTelegram.Schema.IFeedSettings> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestSetSelectedTab obj)
    {
        var settings = await store.UpdateAsync(input.UserId, s => s.OpenAdded = obj.OpenAdded);
        await notifier.NotifyAsync(input.UserId, settings, input.PermAuthKeyId);
        return settings;
    }
}
