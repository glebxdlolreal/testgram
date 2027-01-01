using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Services.Translation;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// Translates feed text and channel posts in request order.
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.translatePosts" /></c></para>
/// </summary>
internal sealed class TranslatePostsHandler(
    MyTelegram.Messenger.Services.Ai.IAiMessageAccess messageAccess,
    ITextTranslationClient translationClient,
    ITranslationEntityCodec entityCodec,
    ITranslationCache translationCache,
    IUserAppService userAppService,
    IObjectMessageSender objectMessageSender,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    : RpcResultObjectHandler<RequestTranslatePosts, MyTelegram.Schema.Messages.ITranslatedText>
{
    protected override async Task<MyTelegram.Schema.Messages.ITranslatedText> HandleCoreAsync(
        IRequestInput input, RequestTranslatePosts obj)
    {
        if (obj.Posts == null || obj.Posts.Count == 0)
            RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();
        var config = options.CurrentValue.Translation;
        if (obj.Posts.Count > Math.Min(20, config.MaxMessagesPerRequest))
            RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();

        var target = TranslationLanguageMap.Resolve(FeedLanguage.Normalize(obj.ToLang, target: true));
        if (target == null)
            RpcErrors.RpcErrors400.ToLangInvalid.ThrowRpcError();

        var items = await LoadItemsAsync(input, obj.Posts);
        if (items.Sum(item => (long)(item.Entities.Count == 0 ? item.Text.Length :
                (entityCodec.Encode(item.Text, item.Entities) ?? item.Text).Length)) > 32000)
            RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
        if (items.Any(item => item.Text.Length > 0) && !translationClient.IsEnabled)
        {
            await ReportTranslationsUnavailableAsync(input);
            RpcErrors.RpcErrors406.TranslationsDisabled.ThrowRpcError();
        }

        var withEntities = config.PreserveEntities && (await userAppService.GetAsync(input.UserId))?.Premium == true;

        var pendingByKey = new Dictionary<string, Item>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item.Text.Length == 0)
            {
                item.Result = new TranslatedText(string.Empty, []);
                continue;
            }

            item.CacheKey = translationCache.BuildKey(item.Text, item.Entities, target!, null, withEntities);
            item.Result = await translationCache.GetAsync(item.CacheKey);
            if (item.Result == null) pendingByKey.TryAdd(item.CacheKey, item);
        }

        if (pendingByKey.Count > 0)
        {
            var pending = pendingByKey.Values.ToList();
            var html = withEntities && pending.Any(item => item.Entities.Count > 0);
            var payload = pending.Select(item =>
                html ? entityCodec.Encode(item.Text, item.Entities) ?? Escape(item.Text) : item.Text).ToList();
            var outcome = await translationClient.TranslateAsync(payload, target!, null, html);
            if (!outcome.Succeeded)
            {
                if (outcome.Failure == TextTranslationFailure.QuotaExceeded)
                    RpcErrors.RpcErrors400.TranslateReqQuotaExceeded.ThrowRpcError();
                if (outcome.Failure == TextTranslationFailure.Timeout)
                    RpcErrors.RpcErrors500.TranslationTimeout.ThrowRpcError();
                RpcErrors.RpcErrors500.TranslateReqFailed.ThrowRpcError();
            }

            if (outcome.Texts == null || outcome.Texts.Count != pending.Count)
                RpcErrors.RpcErrors500.TranslateReqFailed.ThrowRpcError();

            for (var index = 0; index < pending.Count; index++)
            {
                var item = pending[index];
                var translated = outcome.Texts![index];
                if (string.IsNullOrEmpty(translated)) RpcErrors.RpcErrors500.TranslateReqFailed.ThrowRpcError();
                item.Result = html ? entityCodec.Decode(translated, item.Entities) : new TranslatedText(translated, []);
                await translationCache.SetAsync(item.CacheKey, item.Result);
            }

            var translatedByKey = pending.ToDictionary(item => item.CacheKey, item => item.Result!, StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item.Result == null && translatedByKey.TryGetValue(item.CacheKey, out var translated))
                    item.Result = translated;
            }
        }

        if (items.Any(item => item.Result == null)) RpcErrors.RpcErrors500.TranslateReqFailed.ThrowRpcError();
        return new MyTelegram.Schema.Messages.TTranslateResult
        {
            Result = [.. items.Select(item => (ITextWithEntities)new TTextWithEntities
            {
                Text = item.Result!.Text,
                Entities = item.Result!.Entities
            })]
        };
    }

    private async Task<List<Item>> LoadItemsAsync(IRequestInput input, TVector<IInputFeedPost> posts)
    {
        var result = new Item[posts.Count];
        var byPeer = new Dictionary<string, List<(int Index, TInputFeedPost Post)>>();
        for (var index = 0; index < posts.Count; index++)
        {
            if (posts[index] is TInputFeedPostText text)
            {
                result[index] = new Item(text.Text.Text, text.Text.Entities.ToList());
                continue;
            }

            var post = posts[index] as TInputFeedPost;
            if (post?.Peer is not (TInputPeerChannel or TInputPeerChannelFromMessage))
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            if (post!.MsgId <= 0) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            // Include the access hash / from-message context in the grouping key.
            var key = Convert.ToBase64String(post.Peer.ToBytes());
            if (!byPeer.TryGetValue(key, out var group)) byPeer[key] = group = [];
            group.Add((index, post));
        }

        foreach (var group in byPeer.Values)
        {
            try
            {
                var (_, messages) = await messageAccess.ReadAsync(input, group[0].Post.Peer,
                    group.Select(x => x.Post.MsgId).ToList());
                if (messages.Count != group.Count || messages.Any(message => !message.Post))
                    RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
                for (var i = 0; i < group.Count; i++)
                    result[group[i].Index] = new Item(messages[i].Message ?? string.Empty, messages[i].Entities2?.ToList() ?? []);
            }
            catch (RpcException ex) when (ex.RpcError.Message == RpcErrors.RpcErrors400.MsgIdInvalid.Message)
            {
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            }
        }
        return result.ToList();
    }

    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private async Task ReportTranslationsUnavailableAsync(IRequestInput input)
    {
        const string message = "Feed post translation is not available on this server.";
        var date = CurrentDate;
        await objectMessageSender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), new TUpdates
        {
            Updates = [new TUpdateServiceNotification
            {
                InboxDate = date,
                Type = "TranslationsDisabled",
                Message = message,
                Media = new TMessageMediaEmpty(),
                Entities = []
            }],
            Chats = [],
            Users = [],
            Date = date
        });
    }

    private sealed class Item(string text, List<IMessageEntity> entities)
    {
        public string Text { get; } = text;
        public List<IMessageEntity> Entities { get; } = entities;
        public string CacheKey { get; set; } = string.Empty;
        public TranslatedText? Result { get; set; }
    }
}
