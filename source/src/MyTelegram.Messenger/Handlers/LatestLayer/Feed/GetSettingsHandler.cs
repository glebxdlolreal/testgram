namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

using MyTelegram.Messenger.Services.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.getSettings" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class GetSettingsHandler(IFeedSettingsStore store) : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestGetSettings, MyTelegram.Schema.IFeedSettings>
{
    protected override async Task<MyTelegram.Schema.IFeedSettings> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestGetSettings obj) => await store.GetAsync(input.UserId);
}
