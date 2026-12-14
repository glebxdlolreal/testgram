using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stories;

/// <summary>
/// Obtain the list of users that viewed a specific <a href="https://corefork.telegram.org/api/stories">story we posted</a>,
/// including public forwards (<c>storyViewPublicForward</c>) and public reposts (<c>storyViewPublicRepost</c>),
/// honoring <c>forwards_first</c> and <c>reactions_first</c>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 STORY_ID_INVALID The specified story ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/stories.getStoryViewsList"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetStoryViewsListHandler(
    IMongoDatabase mongoDatabase,
    IUserConverterService userConverterService,
    IQueryProcessor queryProcessor,
    IStoryAccessService storyAccessService,
    IBlockCacheAppService blockCacheAppService,
    IFileReferenceHelper? fileReferenceHelper = null,
    IPublicForwardStore? publicForwardStore = null,
    IMessageConverterService? messageConverterService = null,
    IChatConverterService? chatConverterService = null,
    IStoryConfigProvider? config = null)
    : RpcResultObjectHandler<RequestGetStoryViewsList, IStoryViewsList>
{
    private const int MaxLimit = 100;
    private const int DefaultLimit = 20;

    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");
    private readonly IMongoCollection<BsonDocument> _storyViewsCollection =
        mongoDatabase.GetCollection<BsonDocument>("story_views");
    private readonly IMongoCollection<BsonDocument> _reactionsCollection =
        mongoDatabase.GetCollection<BsonDocument>("story_reactions");

    protected override async Task<IStoryViewsList> HandleCoreAsync(IRequestInput input, RequestGetStoryViewsList obj)
    {
        var (peerId, peerType) =
            await storyAccessService.ResolveOwnedPeerAsync(obj.Peer, input.UserId, StoryRight.Edit);

        var story = await _storyCollection
            .Find(Builders<StoryDocument>.Filter.And(
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, peerId),
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, peerType),
                Builders<StoryDocument>.Filter.Eq(s => s.StoryId, obj.Id),
                Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false)))
            .FirstOrDefaultAsync();

        if (story == null)
        {
            RpcErrors.RpcErrors400.StoryIdInvalid.ThrowRpcError();
        }

        if (StoryViewerWindow.Expired(story!, CurrentDate, config) &&
            (await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId)))?.Premium != true)
            RpcErrors.RpcErrors400.PremiumAccountRequired.ThrowRpcError();

        var views = await _storyViewsCollection
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("ownerPeerId", peerId),
                Builders<BsonDocument>.Filter.Eq("ownerPeerType", peerType),
                Builders<BsonDocument>.Filter.Eq("storyId", obj.Id)))
            .ToListAsync();

        var reactions = await LoadReactionsAsync(peerId, peerType, obj.Id);

        var userEntries = views
            .Where(v => v.Contains("viewerUserId"))
            .Select(v => new ViewEntry(
                v["viewerUserId"].ToInt64(),
                v.Contains("date") ? v["date"].ToInt32() : 0))
            .GroupBy(e => e.UserId)
            .Select(g => g.OrderByDescending(e => e.Date).First())
            .ToList();

        HashSet<long>? contactSet = null;
        if (obj.JustContacts)
        {
            var contactIds = await queryProcessor.ProcessAsync(new GetContactUserIdListQuery(input.UserId));
            contactSet = contactIds.ToHashSet();
            userEntries = userEntries.Where(e => contactSet.Contains(e.UserId)).ToList();
        }

        // Load public reposts and public message forwards (skipped only when filtered to non-matching contacts/search).
        var repostDocs = await LoadPublicRepostsAsync(peerId, peerType, obj.Id, input.UserId);
        var forwardMessages = await LoadPublicForwardMessagesAsync(peerId, obj.Id);

        // Collect all user & channel IDs needed for name filtering and entity hydration.
        var allUserIds = userEntries.Select(e => e.UserId).ToHashSet();
        var allChannelIds = new HashSet<long>();

        foreach (var repost in repostDocs)
        {
            if (repost.OwnerPeerType == StoryHelper.PeerTypeChannel)
            {
                allChannelIds.Add(repost.OwnerPeerId);
            }
            else if (repost.OwnerPeerType == StoryHelper.PeerTypeUser)
            {
                allUserIds.Add(repost.OwnerPeerId);
            }
        }

        foreach (var fwdMsg in forwardMessages)
        {
            if (fwdMsg.ToPeerType == PeerType.Channel)
            {
                allChannelIds.Add(fwdMsg.OwnerPeerId);
            }
            else if (fwdMsg.SenderUserId > 0)
            {
                allUserIds.Add(fwdMsg.SenderUserId);
            }
        }

        var allUsers = allUserIds.Count == 0
            ? []
            : await userConverterService.GetUserListAsync(input, allUserIds.ToList(), false, false);
        var usersById = allUsers.ToDictionary(u => u.Id);

        var allChats = allChannelIds.Count == 0 || chatConverterService == null
            ? []
            : await chatConverterService.GetChannelListAsync(input, allChannelIds.ToList());
        var chatsById = allChats.OfType<TChannel>().ToDictionary(c => c.Id, c => (IChat)c);

        // Build unified list of view items (user views, public forwards, public reposts).
        var unified = new List<UnifiedViewItem>(userEntries.Count + repostDocs.Count + forwardMessages.Count);

        foreach (var entry in userEntries)
        {
            if (!string.IsNullOrWhiteSpace(obj.Q) &&
                (!usersById.TryGetValue(entry.UserId, out var u) || !MatchesUserQuery(u, obj.Q)))
            {
                continue;
            }

            unified.Add(new UnifiedViewItem(
                Kind: ViewItemKind.UserView,
                Date: entry.Date,
                HasReaction: reactions.ContainsKey(entry.UserId),
                UserView: entry,
                Repost: null,
                ForwardMessage: null));
        }

        if (!obj.JustContacts)
        {
            foreach (var repost in repostDocs)
            {
                if (!string.IsNullOrWhiteSpace(obj.Q) && !MatchesPeerQuery(repost.OwnerPeerId, repost.OwnerPeerType, usersById, chatsById, obj.Q))
                {
                    continue;
                }

                unified.Add(new UnifiedViewItem(
                    Kind: ViewItemKind.PublicRepost,
                    Date: (int)repost.Date,
                    HasReaction: false,
                    UserView: null,
                    Repost: repost,
                    ForwardMessage: null));
            }

            foreach (var fwdMsg in forwardMessages)
            {
                if (!string.IsNullOrWhiteSpace(obj.Q) &&
                    !MatchesPeerQuery(fwdMsg.OwnerPeerId, StoryHelper.PeerTypeChannel, usersById, chatsById, obj.Q))
                {
                    continue;
                }

                unified.Add(new UnifiedViewItem(
                    Kind: ViewItemKind.PublicForward,
                    Date: fwdMsg.Date,
                    HasReaction: false,
                    UserView: null,
                    Repost: null,
                    ForwardMessage: fwdMsg));
            }
        }

        unified = SortUnified(unified, obj.ForwardsFirst, obj.ReactionsFirst).ToList();

        var totalFiltered = unified.Count;
        var offset = ParseOffset(obj.Offset);
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, MaxLimit) : DefaultLimit;
        var page = unified.Skip(offset).Take(limit).ToList();

        var blockCheckUserIds = page
            .Select(p => p.Kind switch
            {
                ViewItemKind.UserView => p.UserView!.UserId,
                ViewItemKind.PublicRepost when p.Repost!.OwnerPeerType == StoryHelper.PeerTypeUser => p.Repost.OwnerPeerId,
                _ => 0L
            })
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        var blockStates = blockCheckUserIds.Count == 0
            ? new Dictionary<long, (bool Blocked, bool BlockedMyStoriesFrom)>()
            : (await blockCacheAppService.GetPeerBlockStatesAsync(input.UserId, blockCheckUserIds)
               ?? new Dictionary<long, (bool Blocked, bool BlockedMyStoriesFrom)>());

        var storyViews = new TVector<IStoryView>();
        var pageUsers = new TVector<IUser>();
        var pageChats = new TVector<IChat>();
        var addedUserIds = new HashSet<long>();
        var addedChatIds = new HashSet<long>();

        foreach (var item in page)
        {
            switch (item.Kind)
            {
                case ViewItemKind.UserView:
                {
                    var entry = item.UserView!;
                    reactions.TryGetValue(entry.UserId, out var reaction);
                    blockStates.TryGetValue(entry.UserId, out var blockState);

                    storyViews.Add(new TStoryView
                    {
                        UserId = entry.UserId,
                        Date = entry.Date,
                        Reaction = reaction,
                        Blocked = blockState.Blocked,
                        BlockedMyStoriesFrom = blockState.BlockedMyStoriesFrom
                    });

                    if (addedUserIds.Add(entry.UserId) && usersById.TryGetValue(entry.UserId, out var user))
                    {
                        pageUsers.Add((IUser)user);
                    }
                    break;
                }

                case ViewItemKind.PublicRepost:
                {
                    var repost = item.Repost!;
                    var blockState = repost.OwnerPeerType == StoryHelper.PeerTypeUser &&
                                     blockStates.TryGetValue(repost.OwnerPeerId, out var bs)
                        ? bs
                        : (Blocked: false, BlockedMyStoriesFrom: false);

                    var storyItem = fileReferenceHelper != null
                        ? StoryHelper.ConvertToStoryItem(fileReferenceHelper, repost, input.UserId)
                        : new TStoryItem
                        {
                            Id = repost.StoryId,
                            Date = (int)repost.Date,
                            ExpireDate = (int)repost.ExpireDate,
                            Caption = repost.Caption,
                            Media = new TMessageMediaEmpty()
                        };

                    storyViews.Add(new TStoryViewPublicRepost
                    {
                        PeerId = StoryHelper.CreatePeer(repost.OwnerPeerType, repost.OwnerPeerId),
                        Story = storyItem,
                        Blocked = blockState.Blocked,
                        BlockedMyStoriesFrom = blockState.BlockedMyStoriesFrom
                    });

                    if (repost.OwnerPeerType == StoryHelper.PeerTypeChannel)
                    {
                        if (addedChatIds.Add(repost.OwnerPeerId) && chatsById.TryGetValue(repost.OwnerPeerId, out var ch))
                        {
                            pageChats.Add(ch);
                        }
                    }
                    else if (addedUserIds.Add(repost.OwnerPeerId) && usersById.TryGetValue(repost.OwnerPeerId, out var u))
                    {
                        pageUsers.Add((IUser)u);
                    }
                    break;
                }

                case ViewItemKind.PublicForward:
                {
                    var fwdMsg = item.ForwardMessage!;
                    if (messageConverterService == null)
                    {
                        break;
                    }

                    var message = messageConverterService.ToMessage(input.UserId, fwdMsg);
                    storyViews.Add(new TStoryViewPublicForward
                    {
                        Message = message
                    });

                    if (fwdMsg.ToPeerType == PeerType.Channel &&
                        addedChatIds.Add(fwdMsg.OwnerPeerId) &&
                        chatsById.TryGetValue(fwdMsg.OwnerPeerId, out var ch))
                    {
                        pageChats.Add(ch);
                    }
                    break;
                }
            }
        }

        var consumed = offset + page.Count;

        return new TStoryViewsList
        {
            Count = totalFiltered,
            ViewsCount = story!.ViewsCount,
            ForwardsCount = story.ForwardsCount,
            ReactionsCount = story.ReactionsCount,
            Views = storyViews,
            Users = pageUsers,
            Chats = pageChats,
            NextOffset = consumed < totalFiltered ? consumed.ToString() : null
        };
    }

    private async Task<List<StoryDocument>> LoadPublicRepostsAsync(long sourcePeerId, int sourcePeerType, int sourceStoryId, long viewerUserId)
    {
        var reposts = await _storyCollection
            .Find(Builders<StoryDocument>.Filter.And(
                Builders<StoryDocument>.Filter.Eq(s => s.FwdFromPeerId, sourcePeerId),
                Builders<StoryDocument>.Filter.Eq(s => s.FwdFromPeerType, sourcePeerType),
                Builders<StoryDocument>.Filter.Eq(s => s.FwdFromStoryId, sourceStoryId),
                Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false)))
            .SortByDescending(s => s.Date)
            .ToListAsync();

        if (reposts.Count == 0)
        {
            return [];
        }

        var userOwnerIds = reposts
            .Where(r => r.OwnerPeerType == StoryHelper.PeerTypeUser)
            .Select(r => r.OwnerPeerId)
            .Distinct()
            .ToList();

        var context = await storyAccessService.GetViewerContextAsync(viewerUserId, userOwnerIds);
        return storyAccessService.FilterVisible(reposts, viewerUserId, context) ?? [];
    }

    private async Task<List<IMessageReadModel>> LoadPublicForwardMessagesAsync(long sourcePeerId, int sourceStoryId)
    {
        if (publicForwardStore == null || messageConverterService == null)
        {
            return [];
        }

        var page = await publicForwardStore.GetPageAsync(
            new ForwardSourceKey(ForwardSourceType.Story, sourcePeerId, sourceStoryId),
            offset: string.Empty,
            limit: MaxLimit);

        var messages = new List<IMessageReadModel>();
        foreach (var item in page.Items)
        {
            if (item.TargetType != ForwardTargetType.Message)
            {
                continue;
            }

            var msg = await queryProcessor.ProcessAsync(
                new GetMessageByPeerIdAndMessageIdQuery(item.ForwardingPeerId, item.ForwardingMsgId));
            if (msg != null)
            {
                messages.Add(msg);
            }
        }

        return messages;
    }

    private async Task<Dictionary<long, IReaction>> LoadReactionsAsync(long peerId, int peerType, int storyId)
    {
        var docs = await _reactionsCollection
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("storyOwnerPeerId", peerId),
                Builders<BsonDocument>.Filter.Eq("storyOwnerPeerType", peerType),
                Builders<BsonDocument>.Filter.Eq("storyId", storyId)))
            .ToListAsync();

        var result = new Dictionary<long, IReaction>();

        foreach (var doc in docs)
        {
            if (!doc.Contains("userId"))
            {
                continue;
            }

            var reaction = StoryResponseBuilder.ToReaction(doc);
            if (reaction != null)
            {
                result[doc["userId"].ToInt64()] = reaction;
            }
        }

        return result;
    }

    private static IEnumerable<UnifiedViewItem> SortUnified(
        List<UnifiedViewItem> items,
        bool forwardsFirst,
        bool reactionsFirst)
    {
        if (forwardsFirst && reactionsFirst)
        {
            return items
                .OrderByDescending(i => i.Kind is ViewItemKind.PublicForward or ViewItemKind.PublicRepost)
                .ThenByDescending(i => i.HasReaction)
                .ThenByDescending(i => i.Date);
        }

        if (forwardsFirst)
        {
            return items
                .OrderByDescending(i => i.Kind is ViewItemKind.PublicForward or ViewItemKind.PublicRepost)
                .ThenByDescending(i => i.Date);
        }

        if (reactionsFirst)
        {
            return items
                .OrderByDescending(i => i.HasReaction)
                .ThenByDescending(i => i.Date);
        }

        return items.OrderByDescending(i => i.Date);
    }

    private static bool MatchesUserQuery(IUser user, string query)
    {
        if (user is not TUser tUser)
        {
            return false;
        }

        return Contains(tUser.FirstName, query) || Contains(tUser.LastName, query) || Contains(tUser.Username, query);
    }

    private static bool MatchesPeerQuery(
        long peerId,
        int peerType,
        Dictionary<long, TUser> usersById,
        Dictionary<long, IChat> chatsById,
        string query)
    {
        if (peerType == StoryHelper.PeerTypeChannel)
        {
            return chatsById.TryGetValue(peerId, out var chat) &&
                   chat is TChannel ch &&
                   (Contains(ch.Title, query) || Contains(ch.Username, query));
        }

        return usersById.TryGetValue(peerId, out var user) && MatchesUserQuery(user, query);
    }

    private static bool Contains(string? value, string query) =>
        !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static int ParseOffset(string? offset)
    {
        return int.TryParse(offset, out var parsed) && parsed > 0 ? parsed : 0;
    }

    private enum ViewItemKind
    {
        UserView,
        PublicForward,
        PublicRepost
    }

    private sealed record ViewEntry(long UserId, int Date);

    private sealed record UnifiedViewItem(
        ViewItemKind Kind,
        int Date,
        bool HasReaction,
        ViewEntry? UserView,
        StoryDocument? Repost,
        IMessageReadModel? ForwardMessage);
}
