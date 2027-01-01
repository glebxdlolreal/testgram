using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.FeedRanking;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;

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
    IOptions<FeedRankingOptions> rankingOptions)
    : RpcResultObjectHandler<RequestGetForYou, IForYouFeed>
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 100;
    private const int CandidateLimit = 5000;
    private const string InterestCollectionName = "feed_user_interests";
    private const string EventsCollectionName = "feed_events";

    protected override async Task<IForYouFeed> HandleCoreAsync(IRequestInput input, RequestGetForYou obj)
    {
        var limit = obj.Limit is > 0 and <= MaxLimit ? obj.Limit : DefaultLimit;
        var selectedInterests = await GetSelectedInterestsAsync(input.UserId);
        var channelIds = await GetSubscribedChannelIdsAsync(input.UserId);
        var messages = await LoadMessagesAsync(input.UserId, channelIds, obj.Query);
        var events = await LoadEventsAsync(input.UserId);
        var channels = await LoadChannelsAsync(channelIds);

        // The Added feed is the complete subscription stream. For You is the recommendation
        // surface, so the empirical B2 hard filters apply before scoring.
        var candidates = messages
            .Where(PassesHardFilters)
            .Select(message => new ScoredMessage(
                message,
                Score(message, selectedInterests, events, channels)))
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Message.Date)
            .ThenByDescending(item => item.Message.OwnerPeerId)
            .ThenByDescending(item => item.Message.MessageId)
            .ToList();

        candidates = ApplyChannelDiversity(candidates);
        var items = new List<IFeedItem>(limit);
        if (selectedInterests.Count == 0 && items.Count < limit)
        {
            items.Add(new TFeedItemInterestCategories());
        }

        var selectedMessages = candidates.Take(limit - items.Count).Select(item => item.Message).ToList();
        var messageObjects = messageConverterService.ToMessageList(input.UserId, selectedMessages, [], [], []);
        var byKey = selectedMessages.Zip(messageObjects).ToDictionary(pair => MessageKey(pair.First), pair => pair.Second);
        foreach (var group in GroupMessages(selectedMessages))
        {
            if (group.Count == 1)
            {
                items.Add(new TFeedItemMessage { Message = byKey[MessageKey(group[0])] });
            }
            else
            {
                items.Add(new TFeedItemMessageGroup
                {
                    Messages = [.. group.Select(message => byKey[MessageKey(message)])]
                });
            }
        }

        var chatIds = selectedMessages.Select(message => message.OwnerPeerId).Distinct().ToList();
        var chats = chatIds.Count == 0 ? [] : await chatConverterService.GetChannelListAsync(input, chatIds);
        return new TForYouFeed
        {
            Items = [.. items.Take(limit)],
            Chats = [.. chats],
            Users = [],
            RecommendationId = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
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

    private async Task<IReadOnlyCollection<long>> GetSubscribedChannelIdsAsync(long userId)
    {
        return await queryProcessor.ProcessAsync(new GetAllJoinedChannelIdListQuery(userId, ActiveOnly: true));
    }

    private async Task<List<IMessageReadModel>> LoadMessagesAsync(long userId, IReadOnlyCollection<long> channelIds, string? query)
    {
        if (channelIds.Count == 0)
        {
            return [];
        }

        var messagesQuery = new GetMessagesQuery(
            0, MessageType.Unknown, string.IsNullOrWhiteSpace(query) ? null : query.Trim(), null, 0,
            CandidateLimit, null, null, userId, 0,
            JoinedChannelIdList: channelIds.ToList(), BroadcastsOnly: true)
        {
            IsSearchGlobal = true
        };
        var result = await queryProcessor.ProcessAsync(messagesQuery);
        return result.Where(message => message.Post && message.OwnerPeerId > 0).ToList();
    }

    private async Task<IReadOnlyDictionary<long, IChannelReadModel>> LoadChannelsAsync(IReadOnlyCollection<long> channelIds)
    {
        var channels = await queryProcessor.ProcessAsync(new GetChannelByChannelIdListQuery(channelIds.ToList()));
        return channels.ToDictionary(channel => channel.ChannelId);
    }

    private async Task<IReadOnlyDictionary<long, EventScore>> LoadEventsAsync(long userId)
    {
        var rows = await mongoDatabase.GetCollection<BsonDocument>(EventsCollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("user_id", userId))
            .Project(Builders<BsonDocument>.Projection.Include("peer_id").Include("action").Include("recommendation_role"))
            .ToListAsync();
        return rows.Where(row => row.TryGetValue("peer_id", out var peer) && peer.IsNumeric)
            .GroupBy(row => row["peer_id"].ToInt64())
            .ToDictionary(group => group.Key, group => new EventScore(
                group.Count(row => row.GetValue("action", "").ToString() == "like"),
                group.Count(row => row.GetValue("action", "").ToString() == "dislike"),
                group.Count(row => row.GetValue("action", "").ToString() == "open_post" ||
                                  row.GetValue("recommendation_role", "").ToString() is "opened" or "neighbour")));
    }

    private bool PassesHardFilters(IMessageReadModel message)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var age = now - message.Date;
        if (message.Message.Trim().Length < Options.MinTextLength || age < Options.MinAgeSeconds || age > Options.MaxAgeSeconds)
        {
            return false;
        }

        if (message.RichMessage != null || message.MessageActionType is MessageActionType.GiveawayLaunch or MessageActionType.GiveawayResults ||
            message.Media2 is TMessageMediaGiveaway or TMessageMediaGiveawayResults || HasBlockedButton(message.ReplyMarkup2))
        {
            return false;
        }

        return true;
    }

    private static bool HasBlockedButton(IReplyMarkup? markup)
    {
        var labels = markup switch
        {
            TReplyInlineMarkup inline => inline.Rows.SelectMany(row => row.Buttons).Select(button => button.Text),
            TReplyKeyboardMarkup keyboard => keyboard.Rows.SelectMany(row => row.Buttons).Select(button => button.Text),
            _ => []
        };

        return labels.Any(label =>
            label.Contains("subscribe", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("подпис", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("giveaway", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("розыгрыш", StringComparison.OrdinalIgnoreCase));
    }

    private double Score(IMessageReadModel message, IReadOnlySet<int> selectedInterests,
        IReadOnlyDictionary<long, EventScore> events, IReadOnlyDictionary<long, IChannelReadModel> channels)
    {
        var age = Math.Max(Options.MinAgeSeconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - message.Date);
        var length = Math.Min(1000, message.Message.Trim().Length) / 1000d;
        var freshness = 1d - Math.Min(1d, age / (double)Options.MaxAgeSeconds);
        var subscribers = channels.TryGetValue(message.OwnerPeerId, out var channel) ? Math.Max(1, channel.ParticipantsCount ?? 1) : 1;
        var reach = Math.Clamp((message.Views ?? 0) / (double)subscribers, 0, 1);
        var score = length * Options.LengthWeight + freshness * Options.FreshnessWeight + reach * Options.ReachWeight;
        if (message.MessageType is MessageType.Photo or MessageType.Video) score += Options.MediaWeight;
        if (message.Message.Contains("\n\n", StringComparison.Ordinal)) score += Options.ParagraphWeight;
        if (message.HasUrl) score -= Options.ExternalLinkPenalty;
        if (message.FwdHeader != null) score -= Options.RepostPenalty;
        if (message.Message.Contains("реклама", StringComparison.OrdinalIgnoreCase) || message.Message.Contains("#ad", StringComparison.OrdinalIgnoreCase)) score -= Options.AdvertisementPenalty;
        if (message.Message.Contains("эфир", StringComparison.OrdinalIgnoreCase) || message.Message.Contains("webinar", StringComparison.OrdinalIgnoreCase)) score -= Options.EventPenalty;
        if (selectedInterests.Any(id => MatchesInterest(message.Message, id))) score += Options.InterestWeight;
        if (events.TryGetValue(message.OwnerPeerId, out var eventScore))
        {
            score += eventScore.Likes * Options.LikeBoost + eventScore.Opens * Options.OpenBoost - eventScore.Dislikes * Options.DislikePenalty;
        }

        return score;
    }

    private static bool MatchesInterest(string message, int id)
    {
        var keywords = id switch
        {
            1 => new[] { "ai", "ии", "нейросет", "machine learning" },
            2 => new[] { "crypto", "крипт", "bitcoin", "btc", "ethereum" },
            3 => new[] { "biotech", "биотех", "геном", "медицин" },
            4 => new[] { "game", "игр", "гейм" },
            5 => new[] { "sport", "спорт", "матч" },
            6 => new[] { "health", "здоров", "медицин" },
            7 => new[] { "psychology", "психолог", "менталь" },
            8 => new[] { "politic", "полит", "выбор" },
            9 => new[] { "inspiration", "вдохнов", "мотивац" },
            _ => Array.Empty<string>()
        };
        return keywords.Any(keyword => message.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private static List<ScoredMessage> ApplyChannelDiversity(List<ScoredMessage> candidates)
    {
        var result = new List<ScoredMessage>(candidates.Count);
        var deferred = new List<ScoredMessage>();
        long? previousChannel = null;
        foreach (var candidate in candidates)
        {
            if (previousChannel == candidate.Message.OwnerPeerId)
            {
                deferred.Add(candidate);
                continue;
            }

            result.Add(candidate);
            previousChannel = candidate.Message.OwnerPeerId;
        }

        result.AddRange(deferred);
        return result;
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

    private sealed record ScoredMessage(IMessageReadModel Message, double Score);
    private sealed record EventScore(int Likes, int Dislikes, int Opens);
}
