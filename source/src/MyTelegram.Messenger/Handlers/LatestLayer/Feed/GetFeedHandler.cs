using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// Returns the user's added news feed, paged by feed positions.
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.getFeed" /></c></para>
/// </summary>
/// <remarks>Access: [User ?] [Bot ?] [Anonymous ?]</remarks>
internal sealed class GetFeedHandler(
    IQueryProcessor queryProcessor,
    IChatConverterService chatConverterService,
    IMessageConverterService messageConverterService,
    IMongoDatabase mongoDatabase,
    IFeedSources sources,
    IFeedSettingsUpdateNotifier notifier)
    : RpcResultObjectHandler<RequestGetFeed, IFeedMessages>
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;
    private const string ReadCollectionName = "feed_read_positions";

    protected override async Task<IFeedMessages> HandleCoreAsync(IRequestInput input, RequestGetFeed obj)
    {
        var (settings, channelIds) = await sources.ResolveAsync(input.UserId, obj.FilterId, obj.Settings);
        if (obj.Settings != null)
            await notifier.NotifyAsync(input.UserId, settings, input.PermAuthKeyId);
        var readPosition = await ReadPositionAsync(input.UserId, obj.FilterId);
        var offset = obj.OffsetToMaxRead ? readPosition : obj.OffsetPosition;
        var limit = obj.Limit is > 0 and <= MaxLimit ? obj.Limit : DefaultLimit;
        var referenceDate = Cursor(obj.MaxPosition)?.Date ?? offset?.Date ?? (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var settingsKey = $"{settings.ExcludeArchive}:{string.Join(',', settings.FilterIds.Order())}";
        var page = (await queryProcessor.ProcessAsync(new GetFeedMessagesPageQuery(channelIds,
            Cursor(obj.MaxPosition), Cursor(obj.MinPosition), Cursor(offset), obj.AddOffset, limit,
            input.UserId, obj.FilterId, referenceDate, settingsKey))).ToList();
        var hash = ComputeFeedHash(page, settings, readPosition, obj);
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TFeedMessagesNotModified { Settings = settings };
        }

        var messageObjects = messageConverterService.ToMessageList(input.UserId, page, [], [], []);
        var chats = page.Count == 0
            ? new List<IChat>()
            : await chatConverterService.GetChannelListAsync(input, page.Select(message => message.OwnerPeerId).Distinct().ToList());
        return new TFeedMessages
        {
            Settings = settings,
            MaxPosition = page.Count == 0 ? null : ToPosition(page[0]),
            MinPosition = page.Count == 0 ? null : ToPosition(page[^1]),
            ReadMaxPosition = readPosition,
            Messages = [.. messageObjects],
            Chats = [.. chats],
            Users = []
        };
    }

    private async Task<TFeedPosition?> ReadPositionAsync(long userId, int filterId)
    {
        var row = await mongoDatabase.GetCollection<BsonDocument>(ReadCollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", $"{userId}:{filterId}"))
            .FirstOrDefaultAsync();
        if (row == null || !row.TryGetValue("peer_id", out var peerValue))
        {
            return null;
        }

        var peerId = peerValue.ToInt64();
        var peerType = row.TryGetValue("peer_type", out var peerTypeValue) ? (PeerType)peerTypeValue.ToInt32() : PeerType.Channel;
        return new TFeedPosition
        {
            Date = row.GetValue("max_date", 0).ToInt32(),
            Peer = peerType switch
            {
                PeerType.Chat => new TPeerChat { ChatId = peerId },
                PeerType.User or PeerType.Self => new TPeerUser { UserId = peerId },
                _ => new TPeerChannel { ChannelId = peerId }
            },
            Id = row.GetValue("max_msg_id", 0).ToInt32()
        };
    }

    private static FeedCursor? Cursor(IFeedPosition? position)
    {
        if (position == null) return null;
        var peerId = position.Peer switch
        {
            TPeerChannel channel => channel.ChannelId,
            TPeerChat chat => chat.ChatId,
            TPeerUser user => user.UserId,
            _ => 0
        };
        return new FeedCursor(position.Date, peerId, position.Id);
    }

    private static TFeedPosition ToPosition(IMessageReadModel message) => new()
    {
        Date = message.Date,
        Peer = new TPeerChannel { ChannelId = message.OwnerPeerId },
        Id = message.MessageId
    };

    private static long ComputeFeedHash(IReadOnlyCollection<IMessageReadModel> messages, TFeedSettings settings,
        TFeedPosition? readPosition, RequestGetFeed request)
    {
        ulong hash = 0;
        hash = VectorHashHelper.Mix(hash, request.FilterId);
        hash = VectorHashHelper.Mix(hash, request.Limit);
        hash = VectorHashHelper.Mix(hash, request.AddOffset);
        hash = VectorHashHelper.Mix(hash, request.OffsetToMaxRead ? 1 : 0);
        void MixPosition(IFeedPosition? position)
        {
            hash = VectorHashHelper.Mix(hash, position?.Date ?? 0);
            hash = VectorHashHelper.Mix(hash, position?.Id ?? 0);
            hash = VectorHashHelper.Mix(hash, position == null ? 0 : Cursor(position)?.PeerId ?? 0);
        }

        MixPosition(request.MaxPosition);
        MixPosition(request.MinPosition);
        MixPosition(request.OffsetPosition);
        hash = VectorHashHelper.Mix(hash, settings.ExcludeArchive ? 1 : 0);
        hash = VectorHashHelper.Mix(hash, settings.OpenAdded ? 1 : 0);
        hash = VectorHashHelper.Mix(hash, settings.ExpandedView ? 1 : 0);
        hash = VectorHashHelper.Mix(hash, settings.FilterIds.Count);
        foreach (var filterId in settings.FilterIds) hash = VectorHashHelper.Mix(hash, filterId);
        void MixLanguage(string? language)
        {
            hash = VectorHashHelper.Mix(hash, language?.Length ?? 0);
            foreach (var c in language ?? "") hash = VectorHashHelper.Mix(hash, c);
        }
        MixLanguage(settings.ForYouTranslateToLang);
        hash = VectorHashHelper.Mix(hash, settings.ForYouDoNotTranslateLangs?.Count ?? 0);
        foreach (var lang in settings.ForYouDoNotTranslateLangs ?? []) MixLanguage(lang);
        hash = VectorHashHelper.Mix(hash, readPosition?.Date ?? 0);
        hash = VectorHashHelper.Mix(hash, readPosition?.Id ?? 0);
        hash = VectorHashHelper.Mix(hash, Cursor(readPosition)?.PeerId ?? 0);
        foreach (var message in messages)
        {
            hash = VectorHashHelper.Mix(hash, message.Date);
            hash = VectorHashHelper.Mix(hash, message.OwnerPeerId);
            hash = VectorHashHelper.Mix(hash, message.MessageId);
            hash = VectorHashHelper.Mix(hash, message.EditDate ?? message.Date);
        }

        return (long)(hash == 0 ? 1 : hash);
    }
}
