using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.FeedRanking;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Services.FeedCatalog;
using MyTelegram.Queries;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;
using System.Text.RegularExpressions;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// Returns a personalized feed built from posts in the user's active channel subscriptions.
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.getForYou" /></c></para>
/// </summary>
/// <remarks>Access: [User ?] [Bot ?] [Anonymous ?]</remarks>
internal sealed class GetForYouHandler(
    IQueryProcessor queryProcessor,
    IChatConverterService chatConverterService,
    IMessageConverterService messageConverterService,
    IMongoDatabase mongoDatabase,
    IOptions<FeedRankingOptions> rankingOptions,
    IFeedSources sources,
    FeedRecommendations recommendations)
    : RpcResultObjectHandler<RequestGetForYou, IForYouFeed>
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 200;
    private const string InterestCollectionName = "feed_user_interests";
    private const string EventsCollectionName = "feed_events";

    protected override async Task<IForYouFeed> HandleCoreAsync(IRequestInput input, RequestGetForYou obj)
    {
        var limit = obj.Limit is > 0 and <= MaxLimit ? obj.Limit : DefaultLimit;
        var categories = await FeedInterestCatalog.LoadAsync(mongoDatabase);
        var categoriesById = categories.ToDictionary(category => category.Id);
        var selectedInterests = (await GetSelectedInterestsAsync(input.UserId)).Where(categoriesById.ContainsKey).ToHashSet();
        var (settings, channelIds) = await sources.ResolveAsync(input.UserId, 0, null, excludeHidden: true);
        var scope = FeedRecommendations.Scope(obj.Query, limit, channelIds, selectedInterests);
        var servedScope = FeedRecommendations.ServedScope(obj.Query, channelIds, selectedInterests);
        var searchMode = !string.IsNullOrWhiteSpace(obj.Query);
        var servedState = !searchMode
            ? await recommendations.GetServedStateAsync(input.UserId, servedScope)
            : (Posts: new HashSet<(long PeerId, int MessageId)>(), RefreshCursor: (FeedCursor?)null);
        var served = servedState.Posts;

        var recent = searchMode && !obj.Refresh
            ? await recommendations.RecentAsync(input.UserId, scope)
            : null;
        var items = new List<IFeedItem>(limit);
        if (selectedInterests.Count == 0 && items.Count < limit)
        {
            items.Add(new TFeedItemInterestCategories());
        }

        long? recommendationId = recent?.Id;
        List<IMessageReadModel> selectedMessages;
        List<IMessageReadModel> candidateMessages = [];
        if (recent.HasValue)
        {
            (recommendationId, selectedMessages) = recent.Value;
        }
        else
        {
            var candidateLimit = CandidateLimit(channelIds.Count);
            candidateMessages = await LoadMessagesAsync(input.UserId, channelIds, obj.Query, settings,
                offset: obj.Refresh && !searchMode ? servedState.RefreshCursor : null);
            var candidatePoolExhausted = candidateMessages.Count < candidateLimit;
            var messageLimit = limit - items.Count;
            if (!searchMode && messageLimit > 0)
            {
                var knownCandidates = candidateMessages
                    .Select(message => (message.OwnerPeerId, message.MessageId)).ToHashSet();
                for (var extraPage = 0; extraPage < 2; extraPage++)
                {
                    var unservedCount = candidateMessages.Count(message =>
                        !served.Contains((message.OwnerPeerId, message.MessageId)));
                    if (unservedCount >= messageLimit || candidateMessages.Count < candidateLimit ||
                        candidateMessages.Count == 0)
                        break;

                    var last = candidateMessages[^1];
                    var more = await LoadMessagesAsync(input.UserId, channelIds, obj.Query, settings,
                        new FeedCursor(last.Date, last.OwnerPeerId, last.MessageId));
                    candidatePoolExhausted = more.Count < candidateLimit;
                    var additions = more.Where(message => knownCandidates.Add((message.OwnerPeerId, message.MessageId)))
                        .ToList();
                    if (additions.Count == 0)
                        break;

                    candidateMessages.AddRange(additions);
                    if (more.Count < candidateLimit)
                        break;
                }
            }

            var messages = searchMode
                ? candidateMessages
                : candidateMessages.Where(message => !served.Contains((message.OwnerPeerId, message.MessageId))).ToList();
            var events = await LoadEventsAsync(input.UserId);
            var channelReadModels = await LoadChannelsAsync(channelIds);
            var mediaHashes = await LoadMediaHashesAsync(
                mongoDatabase.GetCollection<DocumentReadModel>("eventflow-documentreadmodel"), messages);
            var eligible = messages
                .Where(message => PassesHardFilters(message, allowFreshPosts: false))
                .Select(message => new ScoredMessage(message, Score(message, selectedInterests, categoriesById, events, channelReadModels)))
                .ToList();
            List<IMessageReadModel> SelectPage()
            {
                var candidates = Deduplicate(eligible
                    .OrderByDescending(item => item.Score)
                    .ThenByDescending(item => item.Message.Date)
                    .ThenByDescending(item => item.Message.OwnerPeerId)
                    .ThenByDescending(item => item.Message.MessageId), mediaHashes);
                return ApplyChannelDiversity(candidates, messageLimit).Select(item => item.Message).ToList();
            }

            selectedMessages = SelectPage();
            if (selectedMessages.Count < messageLimit)
            {
                eligible.AddRange(messages
                    .Where(message => IsFreshFallback(message) && PassesHardFilters(message, allowFreshPosts: true))
                    .Select(message => new ScoredMessage(message,
                        Score(message, selectedInterests, categoriesById, events, channelReadModels, freshFallback: true))));
                selectedMessages = SelectPage();
            }

            if (selectedMessages.Count == 0 && obj.Refresh && !searchMode && candidatePoolExhausted)
            {
                await recommendations.ClearServedAsync(input.UserId, servedScope);
                served.Clear();
                candidateMessages = await LoadMessagesAsync(input.UserId, channelIds, obj.Query, settings);
                messages = candidateMessages;
                eligible = messages
                    .Where(message => PassesHardFilters(message, allowFreshPosts: false))
                    .Select(message => new ScoredMessage(message,
                        Score(message, selectedInterests, categoriesById, events, channelReadModels)))
                    .ToList();
                selectedMessages = SelectPage();
                if (selectedMessages.Count < messageLimit)
                {
                    eligible.AddRange(messages
                        .Where(message => IsFreshFallback(message) && PassesHardFilters(message, allowFreshPosts: true))
                        .Select(message => new ScoredMessage(message,
                            Score(message, selectedInterests, categoriesById, events, channelReadModels,
                                freshFallback: true))));
                    selectedMessages = SelectPage();
                }
            }
        }

        var messageObjects = messageConverterService.ToMessageList(input.UserId, selectedMessages, [], [], []);
        var messageItems = BuildMessageItems(selectedMessages, messageObjects);
        items.AddRange(messageItems);
        var returnedMessages = GetReturnedMessages(selectedMessages, messageItems);
        if (!recent.HasValue)
        {
            recommendationId = await recommendations.SaveAsync(input.UserId, scope, obj.Refresh,
                returnedMessages, FindNeighbours(candidateMessages, returnedMessages));
        }

        if (!searchMode)
        {
            await recommendations.MarkServedAsync(input.UserId, servedScope, returnedMessages);
        }

        var chatIds = returnedMessages.Select(message => message.OwnerPeerId).Distinct().ToList();
        var chats = chatIds.Count == 0 ? [] : await chatConverterService.GetChannelListAsync(input, chatIds);
        return new TForYouFeed
        {
            Items = [.. items.Take(limit)],
            Chats = [.. chats],
            Users = [],
            RecommendationId = recommendationId
        };
    }

    private FeedRankingOptions Options => rankingOptions.Value;

    private async Task<HashSet<int>> GetSelectedInterestsAsync(long userId)
    {
        var row = await mongoDatabase.GetCollection<BsonDocument>(InterestCollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", userId.ToString()))
            .FirstOrDefaultAsync();
        if (row == null || !row.TryGetValue("category_ids", out var ids) || !ids.IsBsonArray)
        {
            return [];
        }

        return ids.AsBsonArray.Where(value => value.IsNumeric).Select(value => value.ToInt32()).ToHashSet();
    }

    private async Task<List<IMessageReadModel>> LoadMessagesAsync(long userId, IReadOnlyCollection<long> channelIds,
        string? query, TFeedSettings settings, FeedCursor? offset = null)
    {
        if (channelIds.Count == 0)
        {
            return [];
        }

        var candidateLimit = CandidateLimit(channelIds.Count);
        if (string.IsNullOrWhiteSpace(query))
        {
            var settingsKey = $"{settings.ExcludeArchive}:{string.Join(',', settings.FilterIds.Order())}";
            return (await queryProcessor.ProcessAsync(new GetFeedMessagesPageQuery(channelIds,
                null, null, offset, 0, candidateLimit, userId, 0, settingsKey))).ToList();
        }

        var messagesQuery = new GetMessagesQuery(
            0, MessageType.Unknown, string.IsNullOrWhiteSpace(query) ? null : query.Trim(), null, 0,
            candidateLimit, null, null, userId, 0,
            JoinedChannelIdList: channelIds.ToList(), BroadcastsOnly: true)
        {
            IsSearchGlobal = true
        };
        var result = await queryProcessor.ProcessAsync(messagesQuery);
        return result.Where(message => message.Post && message.OwnerPeerId > 0).ToList();
    }

    private static int CandidateLimit(int channelCount) => Math.Clamp(channelCount * 100, 500, 20_000);

    private async Task<IReadOnlyDictionary<long, IChannelReadModel>> LoadChannelsAsync(IReadOnlyCollection<long> channelIds)
    {
        var channels = await queryProcessor.ProcessAsync(new GetChannelByChannelIdListQuery(channelIds.ToList()));
        return channels.ToDictionary(channel => channel.ChannelId);
    }

    private async Task<IReadOnlyDictionary<long, EventScore>> LoadEventsAsync(long userId)
    {
        var rows = await mongoDatabase.GetCollection<BsonDocument>(EventsCollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("user_id", userId) &
                  Builders<BsonDocument>.Filter.Gte("date", CurrentDate - 86400L * Math.Clamp(Options.EventWindowDays, 1, 365)))
            .Project(Builders<BsonDocument>.Projection.Include("peer_id").Include("action")
                .Include("recommendation_id").Include("recommendation_role"))
            .ToListAsync();
        return rows.Where(row => row.TryGetValue("peer_id", out var peer) && peer.IsNumeric)
            .GroupBy(row => row["peer_id"].ToInt64())
            .ToDictionary(group => group.Key, group => new EventScore(
                group.Count(row => row.GetValue("action", "").ToString() == "like" && IsUsableRecommendationEvent(row)),
                group.Count(row => row.GetValue("action", "").ToString() == "dislike" && IsUsableRecommendationEvent(row)),
                group.Count(row => row["action"] == "open_post" && row.GetValue("recommendation_role", "") == "opened"),
                group.Count(row => row["action"] == "open_post" && row.GetValue("recommendation_role", "") == "neighbour")));
    }

    private static bool IsUsableRecommendationEvent(BsonDocument row) =>
        !row.TryGetValue("recommendation_id", out var id) || id.IsBsonNull ||
        row.GetValue("recommendation_role", "").ToString() != "unknown";

    private bool PassesHardFilters(IMessageReadModel message, bool allowFreshPosts)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var age = now - message.Date;
        var text = message.Message ?? string.Empty;
        if ((!string.IsNullOrEmpty(message.Message) && text.Trim().Length < Options.MinTextLength) ||
            age < 0 || age > Options.MaxAgeSeconds ||
            (!allowFreshPosts && age < Options.MinAgeSeconds))
        {
            return false;
        }

        if (message.RichMessage != null || message.MessageActionType is MessageActionType.GiveawayLaunch or MessageActionType.GiveawayResults ||
            message.Media2 is TMessageMediaGiveaway or TMessageMediaGiveawayResults)
        {
            return false;
        }

        return true;
    }

    private bool IsFreshFallback(IMessageReadModel message)
    {
        var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - message.Date;
        return age >= 0 && age < Options.MinAgeSeconds;
    }

    private double Score(IMessageReadModel message, IReadOnlySet<int> selectedInterests,
        IReadOnlyDictionary<int, FeedInterestCategoryDefinition> categories,
        IReadOnlyDictionary<long, EventScore> events, IReadOnlyDictionary<long, IChannelReadModel> channels,
        bool freshFallback = false)
    {
        var age = Math.Max(Options.MinAgeSeconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - message.Date);
        var text = message.Message ?? string.Empty;
        var length = Math.Min(1000, text.Trim().Length) / 1000d;
        var freshness = 1d - Math.Min(1d, age / (double)Options.MaxAgeSeconds);
        var subscribers = channels.TryGetValue(message.OwnerPeerId, out var channel) ? Math.Max(1, channel.ParticipantsCount ?? 1) : 1;
        var reach = Math.Clamp((message.Views ?? 0) / (double)subscribers, 0, 1);
        var score = length * Options.LengthWeight + freshness * Options.FreshnessWeight + reach * Options.ReachWeight;
        if (message.MessageType is MessageType.Photo or MessageType.Video) score += Options.MediaWeight;
        if (text.Contains("\n\n", StringComparison.Ordinal)) score += Options.ParagraphWeight;
        if (message.HasUrl) score -= Options.ExternalLinkPenalty;
        if (message.FwdHeader != null) score -= Options.RepostPenalty;
        if (text.Contains("реклама", StringComparison.OrdinalIgnoreCase) || text.Contains("#ad", StringComparison.OrdinalIgnoreCase)) score -= Options.AdvertisementPenalty;
        if (text.Contains("эфир", StringComparison.OrdinalIgnoreCase) || text.Contains("webinar", StringComparison.OrdinalIgnoreCase)) score -= Options.EventPenalty;
        if (selectedInterests.Any(id => categories.TryGetValue(id, out var category) && MatchesInterest(text, category.Keywords)))
            score += Options.InterestWeight;
        if (events.TryGetValue(message.OwnerPeerId, out var eventScore))
        {
            score += eventScore.Likes * Options.LikeBoost + eventScore.Opens * Options.OpenBoost +
                     eventScore.Neighbours * Options.NeighbourOpenBoost - eventScore.Dislikes * Options.DislikePenalty;
        }

        return freshFallback ? score * Math.Clamp(Options.FreshFallbackWeight, 0, 1) : score;
    }

    private static bool MatchesInterest(string message, IReadOnlyCollection<string> keywords)
    {
        var tokens = Regex.Matches(message, @"[\p{L}\p{N}]+")
            .Select(match => match.Value.ToLowerInvariant()).ToArray();
        foreach (var keyword in keywords)
        {
            var phrase = Regex.Matches(keyword, @"[\p{L}\p{N}]+")
                .Select(match => match.Value.ToLowerInvariant()).ToArray();
            if (phrase.Length == 0 || phrase.Length > tokens.Length) continue;
            for (var start = 0; start <= tokens.Length - phrase.Length; start++)
            {
                if (phrase.Where((token, index) => tokens[start + index] != token).Any()) continue;
                return true;
            }
        }

        return false;
    }

    internal static async Task<IReadOnlyDictionary<long, string>> LoadMediaHashesAsync(
        IMongoCollection<DocumentReadModel> collection, IReadOnlyCollection<IMessageReadModel> messages)
    {
        var ids = messages.SelectMany(message => message.Media2 switch
            {
                TMessageMediaDocument { Document: TDocument document } => [document.Id],
                TMessageMediaPhoto { Video: TDocument video } => [video.Id],
                _ => Array.Empty<long>()
            })
            .Where(id => id > 0)
            .Distinct()
            .ToList();
        if (ids.Count == 0) return new Dictionary<long, string>();
        // Most file-server documents have no digest. Keep the document-id fallback for those.
        var documents = await collection
            .Find(Builders<DocumentReadModel>.Filter.In(document => document.DocumentId, ids)
                  & Builders<DocumentReadModel>.Filter.Ne(document => document.Sha256, null))
            .Project(document => new { document.DocumentId, document.Sha256 })
            .ToListAsync();
        return documents.Where(document => !string.IsNullOrWhiteSpace(document.Sha256))
            .DistinctBy(document => document.DocumentId)
            .ToDictionary(document => document.DocumentId, document => document.Sha256!);
    }

    private static IReadOnlyCollection<IMessageReadModel> FindNeighbours(
        IReadOnlyCollection<IMessageReadModel> candidates, IReadOnlyCollection<IMessageReadModel> selected)
    {
        var selectedKeys = selected.Select(message => MessageKey(message)).ToHashSet(StringComparer.Ordinal);
        var neighbours = new Dictionary<string, IMessageReadModel>(StringComparer.Ordinal);
        foreach (var channel in candidates.GroupBy(message => message.OwnerPeerId))
        {
            var posts = channel.OrderBy(message => message.MessageId).ToArray();
            var positions = posts.Select((message, index) => (MessageKey(message), index))
                .ToDictionary(item => item.Item1, item => item.index, StringComparer.Ordinal);
            foreach (var message in selected.Where(message => message.OwnerPeerId == channel.Key))
            {
                if (!positions.TryGetValue(MessageKey(message), out var index)) continue;
                if (index > 0 && !selectedKeys.Contains(MessageKey(posts[index - 1])))
                    neighbours[MessageKey(posts[index - 1])] = posts[index - 1];
                if (index + 1 < posts.Length && !selectedKeys.Contains(MessageKey(posts[index + 1])))
                    neighbours[MessageKey(posts[index + 1])] = posts[index + 1];
            }
        }

        return neighbours.Values.ToArray();
    }

    private static IReadOnlyList<ScoredMessage> Deduplicate(IEnumerable<ScoredMessage> candidates,
        IReadOnlyDictionary<long, string> mediaHashes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ScoredMessage>();
        foreach (var candidate in candidates)
        {
            var key = GetContentKey(candidate.Message, mediaHashes);
            if (key != null && !seen.Add(key))
            {
                continue;
            }

            result.Add(candidate);
        }

        return result;
    }

    private IReadOnlyList<ScoredMessage> ApplyChannelDiversity(IReadOnlyList<ScoredMessage> candidates, int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        var maxPerChannel = Math.Max(1, Options.MaxPostsPerChannelPerPage);
        var result = new List<ScoredMessage>(Math.Min(limit, candidates.Count));
        var counts = new Dictionary<long, int>();
        long? previousChannel = null;
        var consumed = new bool[candidates.Count];
        while (result.Count < limit && result.Count < candidates.Count)
        {
            var selectedIndex = -1;
            for (var index = 0; index < candidates.Count; index++)
            {
                if (consumed[index])
                {
                    continue;
                }

                var channelId = candidates[index].Message.OwnerPeerId;
                if (counts.GetValueOrDefault(channelId) >= maxPerChannel || channelId == previousChannel)
                {
                    continue;
                }

                selectedIndex = index;
                break;
            }

            if (selectedIndex < 0)
            {
                for (var index = 0; index < candidates.Count; index++)
                {
                    if (!consumed[index] && counts.GetValueOrDefault(candidates[index].Message.OwnerPeerId) < maxPerChannel)
                    {
                        selectedIndex = index;
                        break;
                    }
                }
            }

            if (selectedIndex < 0)
            {
                break;
            }

            consumed[selectedIndex] = true;
            var selected = candidates[selectedIndex];
            result.Add(selected);
            counts[selected.Message.OwnerPeerId] = counts.GetValueOrDefault(selected.Message.OwnerPeerId) + 1;
            previousChannel = selected.Message.OwnerPeerId;
        }

        return result;
    }

    private static string? GetContentKey(IMessageReadModel message, IReadOnlyDictionary<long, string> mediaHashes)
    {
        var normalizedText = string.Join(' ', (message.Message ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();
        if (normalizedText.Length > 0)
        {
            return $"text:{normalizedText}";
        }

        return message.Media2 switch
        {
            TMessageMediaPhoto { Video: TDocument video } when mediaHashes.TryGetValue(video.Id, out var hash) => $"media:{hash}",
            TMessageMediaPhoto { Photo: TPhoto photo } => $"photo:{photo.Id}",
            TMessageMediaDocument { Document: TDocument document } when mediaHashes.TryGetValue(document.Id, out var hash) => $"media:{hash}",
            TMessageMediaDocument { Document: TDocument document } => $"document:{document.Id}",
            _ => null
        };
    }

    private static IEnumerable<List<IMessageReadModel>> GroupMessages(IReadOnlyList<IMessageReadModel> messages)
    {
        var groups = new List<List<IMessageReadModel>>();
        foreach (var message in messages)
        {
            if (message.GroupedId is > 0 && groups.LastOrDefault() is { } last && last[0].GroupedId == message.GroupedId && last[0].OwnerPeerId == message.OwnerPeerId)
            {
                last.Add(message);
            }
            else
            {
                groups.Add([message]);
            }
        }

        return groups;
    }

    private static string MessageKey(IMessageReadModel message) => $"{message.OwnerPeerId}:{message.MessageId}";

    internal static IReadOnlyCollection<IFeedItem> BuildMessageItems(
        IReadOnlyList<IMessageReadModel> selectedMessages, IReadOnlyCollection<IMessage> messageObjects)
    {
        var byKey = new Dictionary<(long OwnerPeerId, int MessageId), IMessage>();
        foreach (var message in messageObjects)
        {
            if (message is TMessage { PeerId: TPeerChannel peer } channelMessage)
                byKey.TryAdd((peer.ChannelId, channelMessage.Id), message);
        }

        var items = new List<IFeedItem>();
        foreach (var group in GroupMessages(selectedMessages))
        {
            var convertedMessages = new List<IMessage>(group.Count);
            foreach (var message in group)
            {
                if (!byKey.TryGetValue((message.OwnerPeerId, message.MessageId), out var converted))
                {
                    convertedMessages.Clear();
                    break;
                }
                convertedMessages.Add(converted);
            }

            if (convertedMessages.Count != group.Count) continue;
            if (convertedMessages.Count == 1)
                items.Add(new TFeedItemMessage { Message = convertedMessages[0] });
            else
                items.Add(new TFeedItemMessageGroup { Messages = [.. convertedMessages] });
        }

        return items;
    }

    private static IReadOnlyCollection<IMessageReadModel> GetReturnedMessages(
        IReadOnlyCollection<IMessageReadModel> selectedMessages, IReadOnlyCollection<IFeedItem> items)
    {
        var keys = new HashSet<(long PeerId, int MessageId)>();
        foreach (var item in items)
        {
            if (item is TFeedItemMessage { Message: TMessage { PeerId: TPeerChannel peer } message })
            {
                keys.Add((peer.ChannelId, message.Id));
            }
            else if (item is TFeedItemMessageGroup group)
            {
                foreach (var groupMessage in group.Messages.OfType<TMessage>())
                {
                    if (groupMessage.PeerId is TPeerChannel channel)
                        keys.Add((channel.ChannelId, groupMessage.Id));
                }
            }
        }

        return selectedMessages.Where(message => keys.Contains((message.OwnerPeerId, message.MessageId))).ToArray();
    }

    private sealed record ScoredMessage(IMessageReadModel Message, double Score);
    private sealed record EventScore(int Likes, int Dislikes, int Opens, int Neighbours);
}
