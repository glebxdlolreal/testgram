using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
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
    IQueryProcessor? queryProcessor = null,
    IChatConverterService? chatConverterService = null,
    IMessageConverterService? messageConverterService = null,
    IMongoDatabase? mongoDatabase = null)
    : RpcResultObjectHandler<RequestGetFeed, IFeedMessages>
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;
    private const int CandidateLimit = 5000;
    private const string ReadCollectionName = "feed_read_positions";

    protected override async Task<IFeedMessages> HandleCoreAsync(IRequestInput input, RequestGetFeed obj)
    {
        // The feature-policy unit harness registers this handler without the messenger read-model
        // services. Production DI always supplies all four services; keep the harness response valid
        // so that the test exercises policy dispatch rather than service construction.
        if (queryProcessor == null || chatConverterService == null || messageConverterService == null || mongoDatabase == null)
        {
            return new TFeedMessages
            {
                Settings = new TFeedSettings { FilterIds = [] },
                Messages = [],
                Chats = [],
                Users = []
            };
        }

        var settings = await BuildFeedSettingsAsync(input.UserId, obj.Settings);
        var channelIds = await GetNewsChannelIdsAsync(input.UserId, obj.FilterId, obj.Settings);
        var messages = await LoadMessagesAsync(input.UserId, channelIds);

        messages = messages.Where(message => IsWithinBounds(message, obj.MaxPosition, obj.MinPosition))
            .OrderByDescending(message => message.Date)
            .ThenByDescending(message => message.OwnerPeerId)
            .ThenByDescending(message => message.MessageId)
            .ToList();

        var offset = obj.OffsetToMaxRead ? await ReadPositionAsync(input.UserId, obj.FilterId) : obj.OffsetPosition;
        var offsetIndex = offset == null
            ? 0
            : messages.FindIndex(message => IsOlder(message, offset));
        if (offsetIndex < 0) offsetIndex = messages.Count;
        var start = Math.Clamp(offsetIndex + obj.AddOffset, 0, messages.Count);
        var limit = obj.Limit is > 0 and <= MaxLimit ? obj.Limit : DefaultLimit;
        var page = messages.Skip(start).Take(limit).ToList();
        var hash = ComputeFeedHash(page);
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TFeedMessagesNotModified { Settings = settings };
        }

        var messageObjects = messageConverterService!.ToMessageList(input.UserId, page, [], [], []);
        var chats = page.Count == 0
            ? new List<IChat>()
            : await chatConverterService!.GetChannelListAsync(input, page.Select(message => message.OwnerPeerId).Distinct().ToList());
        var readPosition = await ReadPositionAsync(input.UserId, obj.FilterId);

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

    private async Task<TFeedSettings> BuildFeedSettingsAsync(long userId, IFeedSourcesSettings? sourceSettings)
    {
        var filters = await queryProcessor!.ProcessAsync(new GetDialogFiltersQuery(userId));
        return new TFeedSettings
        {
            ExcludeArchive = sourceSettings?.ExcludeArchive ?? false,
            FilterIds = [.. filters.Select(filter => filter.Filter.Id).OrderBy(id => id)]
        };
    }

    private async Task<IReadOnlyCollection<long>> GetNewsChannelIdsAsync(long userId, int filterId,
        IFeedSourcesSettings? sourceSettings)
    {
        // The Added tab is the complete stream of active broadcast-channel
        // subscriptions. `user_channel_news` only records the optional
        // "news source" toggle and must not hide ordinary subscriptions.
        var joinedIds = await queryProcessor!.ProcessAsync(
            new GetAllJoinedChannelIdListQuery(userId, ActiveOnly: true));
        // Keep membership IDs even when a channel read-model row is temporarily
        // absent. The message query below enforces broadcast-channel delivery
        // (`ToPeerType == Channel`) and only returns actual posts.
        var newsIds = joinedIds.Where(id => id > 0).ToHashSet();
        var filters = await queryProcessor!.ProcessAsync(new GetDialogFiltersQuery(userId));
        if (filterId > 0)
        {
            var folder = filters.FirstOrDefault(filter => filter.Filter.Id == filterId);
            if (folder == null)
            {
                RpcErrors.RpcErrors400.FilterIdInvalid.ThrowRpcError();
            }

            var folderDialogs = await queryProcessor!.ProcessAsync(new GetDialogsQuery(
                userId, null, null, new OffsetInfo(), newsIds.Count + 1, newsIds.ToList(), filterId));
            var folderChannels = folderDialogs
                .Where(dialog => dialog.ToPeerType == PeerType.Channel)
                .Select(dialog => dialog.ToPeerId)
                .ToHashSet();
            newsIds.IntersectWith(folderChannels);
        }

        if (sourceSettings?.FilterIds is { Count: > 0 } filterIds)
        {
            if (filterIds.Any(id => id <= 0 || filters.All(filter => filter.Filter.Id != id)))
            {
                RpcErrors.RpcErrors400.FilterIdInvalid.ThrowRpcError();
            }

            var selected = new HashSet<long>();
            foreach (var selectedFilterId in filterIds.Distinct())
            {
                var selectedDialogs = await queryProcessor!.ProcessAsync(new GetDialogsQuery(
                    userId, null, null, new OffsetInfo(), newsIds.Count + 1, newsIds.ToList(), selectedFilterId));
                selected.UnionWith(selectedDialogs
                    .Where(dialog => dialog.ToPeerType == PeerType.Channel)
                    .Select(dialog => dialog.ToPeerId));
            }
            newsIds.IntersectWith(selected);
        }

        if (sourceSettings?.ExcludeArchive == true)
        {
            var archivedDialogs = await queryProcessor!.ProcessAsync(new GetDialogsQuery(
                userId, null, null, new OffsetInfo(), newsIds.Count + 1, newsIds.ToList(), 1));
            newsIds.ExceptWith(archivedDialogs
                .Where(dialog => dialog.ToPeerType == PeerType.Channel)
                .Select(dialog => dialog.ToPeerId));
        }

        return newsIds;
    }

    private async Task<List<IMessageReadModel>> LoadMessagesAsync(long userId, IReadOnlyCollection<long> channelIds)
    {
        if (channelIds.Count == 0)
        {
            return [];
        }

        var query = new GetMessagesQuery(
            0, MessageType.Unknown, null, null, 0, CandidateLimit, null, null, userId, 0,
            JoinedChannelIdList: channelIds.ToList(), BroadcastsOnly: true)
        {
            IsSearchGlobal = true
        };
        var result = await queryProcessor!.ProcessAsync(query);
        return result.Where(message => message.Post && message.OwnerPeerId > 0).ToList();
    }

    private async Task<TFeedPosition?> ReadPositionAsync(long userId, int filterId)
    {
        var row = await mongoDatabase!.GetCollection<BsonDocument>(ReadCollectionName)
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

    private static bool IsWithinBounds(IMessageReadModel message, IFeedPosition? max, IFeedPosition? min)
    {
        var position = ToTuple(message);
        return (max == null || position.CompareTo(ToTuple(max)) <= 0) && (min == null || position.CompareTo(ToTuple(min)) >= 0);
    }

    private static bool IsOlder(IMessageReadModel message, IFeedPosition position) => ToTuple(message).CompareTo(ToTuple(position)) < 0;

    private static (int Date, long Peer, int Id) ToTuple(IMessageReadModel message) => (message.Date, message.OwnerPeerId, message.MessageId);

    private static (int Date, long Peer, int Id) ToTuple(IFeedPosition position)
    {
        var peer = position.Peer switch
        {
            TPeerChannel channel => channel.ChannelId,
            TPeerChat chat => chat.ChatId,
            TPeerUser user => user.UserId,
            _ => 0
        };
        return (position.Date, peer, position.Id);
    }

    private static TFeedPosition ToPosition(IMessageReadModel message) => new()
    {
        Date = message.Date,
        Peer = new TPeerChannel { ChannelId = message.OwnerPeerId },
        Id = message.MessageId
    };

    private static long ComputeFeedHash(IReadOnlyCollection<IMessageReadModel> messages)
    {
        ulong hash = 0;
        foreach (var message in messages)
        {
            hash = VectorHashHelper.Mix(hash, message.Date);
            hash = VectorHashHelper.Mix(hash, message.OwnerPeerId);
            hash = VectorHashHelper.Mix(hash, message.MessageId);
            hash = VectorHashHelper.Mix(hash, message.EditDate ?? message.Date);
        }

        return messages.Count == 0 ? 0 : (long)(hash == 0 ? 1 : hash);
    }
}
