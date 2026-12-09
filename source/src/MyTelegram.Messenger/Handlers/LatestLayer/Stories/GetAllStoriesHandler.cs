using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stories;

/// <summary>
/// Fetch the list of active (or hidden) stories, see <a href="https://corefork.telegram.org/api/stories#watching-stories">here »</a> for more info on watching stories.
/// Computes a deterministic <c>state</c> hash and returns <c>stories.allStoriesNotModified</c> when
/// unchanged; honors per-peer <c>hidden: false</c> overrides even when <c>allHidden == true</c>.
/// <para><c>See <a href="https://corefork.telegram.org/method/stories.getAllStories"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetAllStoriesHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IStoryAccessService storyAccessService,
    IStoryResponseBuilder storyResponseBuilder,
    IFileReferenceHelper fileReferenceHelper)
    : RpcResultObjectHandler<RequestGetAllStories, IAllStories>
{
    private const int PeerPageSize = 100;

    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");
    private readonly IMongoCollection<BsonDocument> _storyReadsCollection =
        mongoDatabase.GetCollection<BsonDocument>("story_reads");
    private readonly IMongoCollection<BsonDocument> _hiddenCollection =
        mongoDatabase.GetCollection<BsonDocument>("story_hidden_peers");

    protected override async Task<IAllStories> HandleCoreAsync(IRequestInput input, RequestGetAllStories obj)
    {
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var (perPeerHidden, allHidden) = await LoadHiddenAsync(input.UserId);

        var contactIds = await queryProcessor.ProcessAsync(new GetContactUserIdListQuery(input.UserId)) ?? [];
        var channelIds = await queryProcessor.ProcessAsync(new GetChannelIdListByUserIdQuery(input.UserId)) ?? [];

        // The caller's own stories always belong in their own list.
        var visibleUserIds = contactIds.Append(input.UserId).Distinct().ToList();

        var stories = await LoadCandidateStoriesAsync(visibleUserIds, channelIds.Distinct().ToList(), currentTime);

        var context = await storyAccessService.GetViewerContextAsync(
            input.UserId,
            stories.Where(s => s.OwnerPeerType == StoryHelper.PeerTypeUser).Select(s => s.OwnerPeerId));

        var visible = storyAccessService.FilterVisible(stories, input.UserId, context);

        var groups = visible
            .GroupBy(s => (OwnerPeerId: s.OwnerPeerId, OwnerPeerType: s.OwnerPeerType))
            .Where(g => IsInRequestedSection(g.Key.OwnerPeerId, g.Key.OwnerPeerType, perPeerHidden, allHidden, obj.Hidden))
            .OrderByDescending(g => g.Max(s => s.Date))
            .ToList();

        var readsMap = await LoadReadsAsync(input.UserId);
        var stateHash = ComputeStateHash(obj.Hidden, allHidden, groups, readsMap, context.StealthMode);

        // When refreshing (next == false) and the caller already has the exact same state, short-circuit.
        if (!obj.Next && !string.IsNullOrEmpty(obj.State) && string.Equals(obj.State, stateHash, StringComparison.Ordinal))
        {
            return new TAllStoriesNotModified
            {
                State = stateHash,
                StealthMode = BuildStealthMode(context.StealthMode)
            };
        }

        var totalPeerCount = groups.Count;
        var offset = ParseOffset(obj.State, obj.Next);
        var page = groups.Skip(offset).Take(PeerPageSize).ToList();

        var pagedStories = page.SelectMany(g => g).ToList();
        var sentReactions = await storyResponseBuilder.GetSentReactionsAsync(pagedStories, input.UserId);

        var peerStoriesList = new TVector<MyTelegram.Schema.IPeerStories>();

        foreach (var group in page)
        {
            var ownerPeerId = group.Key.OwnerPeerId;
            var ownerPeerType = group.Key.OwnerPeerType;
            var isOwner = ownerPeerType == StoryHelper.PeerTypeUser && ownerPeerId == input.UserId;

            var storyItems = new TVector<IStoryItem>();
            foreach (var story in group.OrderBy(s => s.StoryId))
            {
                sentReactions.TryGetValue((ownerPeerId, ownerPeerType, story.StoryId), out var sentReaction);
                storyItems.Add(StoryHelper.ConvertToStoryItem(fileReferenceHelper, story, input.UserId, sentReaction, isOwner));
            }

            readsMap.TryGetValue((ownerPeerId, ownerPeerType), out var maxReadId);

            peerStoriesList.Add(new MyTelegram.Schema.TPeerStories
            {
                Peer = StoryHelper.CreatePeer(ownerPeerType, ownerPeerId),
                Stories = storyItems,
                MaxReadId = maxReadId > 0 ? maxReadId : null
            });
        }

        var peers = await storyResponseBuilder.BuildPeersAsync(input, pagedStories);

        var consumed = offset + page.Count;
        var hasMore = consumed < totalPeerCount;

        return new TAllStories
        {
            Chats = peers.Chats,
            Users = peers.Users,
            StealthMode = BuildStealthMode(context.StealthMode),
            HasMore = hasMore,
            Count = totalPeerCount,
            State = hasMore ? $"{stateHash}:{consumed}" : stateHash,
            PeerStories = peerStoriesList
        };
    }

    private static string ComputeStateHash(
        bool requestedHidden,
        bool allHidden,
        List<IGrouping<(long OwnerPeerId, int OwnerPeerType), StoryDocument>> groups,
        Dictionary<(long, int), int> readsMap,
        StoryStealthDocument? stealth)
    {
        var sb = new StringBuilder();
        sb.Append(requestedHidden ? '1' : '0')
            .Append('|')
            .Append(allHidden ? '1' : '0')
            .Append('|')
            .Append(stealth?.ActiveUntilDate ?? 0)
            .Append('|')
            .Append(stealth?.CooldownUntilDate ?? 0);

        foreach (var group in groups)
        {
            readsMap.TryGetValue((group.Key.OwnerPeerId, group.Key.OwnerPeerType), out var maxReadId);
            sb.Append(';')
                .Append(group.Key.OwnerPeerType)
                .Append(':')
                .Append(group.Key.OwnerPeerId)
                .Append(':')
                .Append(maxReadId);

            foreach (var s in group.OrderBy(x => x.StoryId))
            {
                sb.Append(',')
                    .Append(s.StoryId)
                    .Append(':')
                    .Append(s.Date)
                    .Append(':')
                    .Append(s.ExpireDate)
                    .Append(':')
                    .Append(s.Edited ? '1' : '0')
                    .Append(':')
                    .Append(s.Pinned ? '1' : '0')
                    .Append(':')
                    .Append(s.Caption ?? string.Empty);
            }
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hashBytes.AsSpan(0, 12)).ToLowerInvariant();
    }

    private async Task<List<StoryDocument>> LoadCandidateStoriesAsync(
        List<long> userIds,
        List<long> channelIds,
        long currentTime)
    {
        if (userIds.Count == 0 && channelIds.Count == 0)
        {
            return [];
        }

        var filterBuilder = Builders<StoryDocument>.Filter;
        var ownerFilters = new List<FilterDefinition<StoryDocument>>();

        if (userIds.Count > 0)
        {
            ownerFilters.Add(filterBuilder.And(
                filterBuilder.Eq(s => s.OwnerPeerType, StoryHelper.PeerTypeUser),
                filterBuilder.In(s => s.OwnerPeerId, userIds)));
        }

        if (channelIds.Count > 0)
        {
            ownerFilters.Add(filterBuilder.And(
                filterBuilder.Eq(s => s.OwnerPeerType, StoryHelper.PeerTypeChannel),
                filterBuilder.In(s => s.OwnerPeerId, channelIds)));
        }

        var filter = filterBuilder.And(
            filterBuilder.Eq(s => s.Deleted, false),
            filterBuilder.Lte(s => s.Date, currentTime),
            filterBuilder.Gte(s => s.ExpireDate, currentTime),
            filterBuilder.Or(ownerFilters));

        return await _storyCollection.Find(filter).SortByDescending(s => s.Date).ToListAsync();
    }

    /// <summary>
    /// Reads both explicit per-peer hidden overrides (<c>true</c> and <c>false</c>) and the global
    /// <c>allHidden</c> flag written by <c>stories.toggleAllStoriesHidden</c>.
    /// </summary>
    private async Task<(Dictionary<(long, int), bool> perPeerHidden, bool allHidden)> LoadHiddenAsync(long userId)
    {
        var docs = await _hiddenCollection
            .Find(Builders<BsonDocument>.Filter.Eq("userId", userId))
            .ToListAsync();

        var perPeerHidden = new Dictionary<(long, int), bool>();
        var allHidden = false;

        foreach (var doc in docs)
        {
            if (!doc.Contains("peerId") || !doc.Contains("hidden"))
            {
                continue;
            }

            var peerId = doc["peerId"].ToInt64();
            var hidden = doc["hidden"].AsBoolean;

            if (peerId == ToggleAllStoriesHiddenHandler.AllPeersId)
            {
                allHidden = hidden;
            }
            else
            {
                var peerType = doc.Contains("peerType") && doc["peerType"].IsInt32
                    ? doc["peerType"].AsInt32
                    : StoryHelper.PeerTypeUser;
                perPeerHidden[(peerId, peerType)] = hidden;
            }
        }

        return (perPeerHidden, allHidden);
    }

    /// <summary>
    /// Decides whether a peer belongs to the requested section. An explicit per-peer setting
    /// (<c>hidden: false</c> or <c>hidden: true</c>) overrides the global <c>allHidden</c> default.
    /// </summary>
    private static bool IsInRequestedSection(
        long ownerPeerId,
        int ownerPeerType,
        Dictionary<(long, int), bool> perPeerHidden,
        bool allHidden,
        bool requestedHidden)
    {
        var isHidden = perPeerHidden.TryGetValue((ownerPeerId, ownerPeerType), out var explicitHidden)
            ? explicitHidden
            : allHidden;
        return isHidden == requestedHidden;
    }

    private async Task<Dictionary<(long, int), int>> LoadReadsAsync(long userId)
    {
        var reads = await _storyReadsCollection
            .Find(Builders<BsonDocument>.Filter.Eq("userId", userId))
            .ToListAsync();

        var readsMap = new Dictionary<(long, int), int>();

        foreach (var doc in reads)
        {
            if (!doc.Contains("ownerPeerId") || !doc.Contains("ownerPeerType"))
            {
                continue;
            }

            readsMap[(doc["ownerPeerId"].ToInt64(), doc["ownerPeerType"].AsInt32)] =
                doc.Contains("maxReadId") ? doc["maxReadId"].ToInt32() : 0;
        }

        return readsMap;
    }

    private static int ParseOffset(string? state, bool next)
    {
        if (!next || string.IsNullOrEmpty(state))
        {
            return 0;
        }

        var colonIdx = state.LastIndexOf(':');
        var raw = colonIdx >= 0 ? state[(colonIdx + 1)..] : state;
        return int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 0;
    }

    private static IStoriesStealthMode BuildStealthMode(StoryStealthDocument? stealth)
    {
        return new TStoriesStealthMode
        {
            ActiveUntilDate = stealth?.ActiveUntilDate,
            CooldownUntilDate = stealth?.CooldownUntilDate
        };
    }
}
