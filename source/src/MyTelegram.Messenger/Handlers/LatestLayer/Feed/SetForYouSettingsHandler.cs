namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

using MyTelegram.Messenger.Services.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.setForYouSettings" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class SetForYouSettingsHandler(IFeedSettingsStore store, IFeedSettingsUpdateNotifier notifier) : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestSetForYouSettings, MyTelegram.Schema.IFeedSettings>
{
    protected override async Task<MyTelegram.Schema.IFeedSettings> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestSetForYouSettings obj)
    {
        var translate = obj.TranslateToLang == null ? null : FeedLanguage.Normalize(obj.TranslateToLang);
        var langs = obj.DoNotTranslateLangs?.Select(lang => FeedLanguage.Normalize(lang)).ToList();
        var settings = await store.UpdateAsync(input.UserId, s =>
        {
            s.ForYouTranslateToLang = translate;
            if (obj.DoNotTranslateLangs != null) s.ForYouDoNotTranslateLangs = [.. langs!];
        });
        await notifier.NotifyAsync(input.UserId, settings, input.PermAuthKeyId);
        return settings;
    }
}
