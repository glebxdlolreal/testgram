namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

using MyTelegram.Messenger.Services.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.setExpandedView" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class SetExpandedViewHandler(IFeedSettingsStore store, IFeedSettingsUpdateNotifier notifier) : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestSetExpandedView, MyTelegram.Schema.IFeedSettings>
{
    protected override async  Task<MyTelegram.Schema.IFeedSettings> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestSetExpandedView obj)
    {
        var settings = await store.UpdateAsync(input.UserId, s => s.ExpandedView = obj.ExpandedView);
        await notifier.NotifyAsync(input.UserId, settings, input.PermAuthKeyId);
        return settings;
    }
}
