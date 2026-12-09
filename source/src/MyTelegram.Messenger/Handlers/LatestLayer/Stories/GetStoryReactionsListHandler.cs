using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stories;

/// <summary>
/// Get the <a href="https://corefork.telegram.org/api/reactions">reaction</a> and interaction list of a
/// <a href="https://corefork.telegram.org/api/stories">story</a> posted to a channel, including public
/// forwards (<c>storyReactionPublicForward</c>) and public reposts (<c>storyReactionPublicRepost</c>),
/// honoring <c>forwards_first</c>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 STORY_ID_INVALID The specified story ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/stories.getStoryReactionsList"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetStoryReactionsListHandler(
    IMongoDatabase mongoDatabase,
    IUserConverterService userConverterService,
    IStoryAccessService storyAccessService,
    IQueryProcessor? queryProcessor = null,
    IFileReferenceHelper? fileReferenceHelper = null,
    IPublicForwardStore? publicForwardStore = null,
    IMessageConverterService? messageConverterService = null,
    IChatConverterService? chatConverterService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Stories.RequestGetStoryReactionsList,
        MyTelegram.Schema.Stories.IStoryReactionsList>
{
    private const int MaxLimit = 100;
    private const int DefaultLimit = 20;

    private readonly IMongoCollection<BsonDocument> _reactionsCollection =
        mongoDatabase.GetCollection<BsonDocument>("story_reactions");
    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");

    protected override async Task<MyTelegram.Schema.Stories.IStoryReactionsList> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Stories.RequestGetStoryReactionsList obj)
    {
        var (peerId, peerType) =
            await storyAccessService.ResolveOwnedPeerAsync(obj.Peer, input.UserId, StoryRight.Edit);

        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("storyOwnerPeerId", peerId),
            Builders<BsonDocument>.Filter.Eq("storyOwnerPeerType", peerType),
            Builders<BsonDocument>.Filter.Eq("storyId", obj.Id)
        );

        var hasReactionFilter = TryDescribeReaction(obj.Reaction, out var reactionValue, out var reactionType);
        if (hasReactionFilter)
        {
            filter = Builders<BsonDocument>.Filter.And(
                filter,
                Builders<BsonDocument>.Filter.Eq("reaction", reactionValue),
                Builders<BsonDocument>.Filter.Eq("type", reactionType));
        }

        var docs = await _reactionsCollection.Find(filter).ToListAsync();

        var items = new List<UnifiedReactionItem>();
        foreach (var doc in docs)
        {
            if (!doc.Contains("userId"))
            {
                continue;
            }

            var reaction = StoryResponseBuilder.ToReaction(doc);
            if (reaction == null)
            {
                continue;
            }

            items.Add(new UnifiedReactionItem(
                Kind: ReactionItemKind.UserReaction,
                Date: (int)GetInt64(doc.GetValue("date", BsonNull.Value)),
                UserReaction: new ReactionEntry(GetInt64(doc.GetValue("userId", BsonNull.Value)), (int)GetInt64(doc.GetValue("date", BsonNull.Value)), reaction),
                Repost: null,
                ForwardMessage: null));
        }

        // Public forwards and public reposts are included when not filtering to a specific emoji reaction.
        if (!hasReactionFilter)
        {
            var reposts = await LoadPublicRepostsAsync(peerId, peerType, obj.Id, input.UserId);
            foreach (var repost in reposts)
            {
                items.Add(new UnifiedReactionItem(
                    Kind: ReactionItemKind.PublicRepost,
                    Date: (int)repost.Date,
                    UserReaction: null,
                    Repost: repost,
                    ForwardMessage: null));
            }

            var forwardMessages = await LoadPublicForwardMessagesAsync(peerId, obj.Id);
            foreach (var fwdMsg in forwardMessages)
            {
                items.Add(new UnifiedReactionItem(
                    Kind: ReactionItemKind.PublicForward,
                    Date: fwdMsg.Date,
                    UserReaction: null,
                    Repost: null,
                    ForwardMessage: fwdMsg));
            }
        }

        items = obj.ForwardsFirst
            ? items
                .OrderByDescending(i => i.Kind is ReactionItemKind.PublicForward or ReactionItemKind.PublicRepost)
                .ThenByDescending(i => i.Date)
                .ToList()
            : items.OrderByDescending(i => i.Date).ToList();

        var totalCount = items.Count;
        var offset = int.TryParse(obj.Offset, out var parsedOffset) && parsedOffset > 0 ? parsedOffset : 0;
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, MaxLimit) : DefaultLimit;
        var page = items.Skip(offset).Take(limit).ToList();

        var pageUserIds = new HashSet<long>();
        var pageChannelIds = new HashSet<long>();
        var storyReactions = new TVector<IStoryReaction>();

        foreach (var item in page)
        {
            switch (item.Kind)
            {
                case ReactionItemKind.UserReaction:
                {
                    var entry = item.UserReaction!;
                    pageUserIds.Add(entry.UserId);
                    storyReactions.Add(new TStoryReaction
                    {
                        Reaction = entry.Reaction,
                        PeerId = new TPeerUser { UserId = entry.UserId },
                        Date = entry.Date
                    });
                    break;
                }

                case ReactionItemKind.PublicRepost:
                {
                    var repost = item.Repost!;
                    if (repost.OwnerPeerType == StoryHelper.PeerTypeChannel)
                    {
                        pageChannelIds.Add(repost.OwnerPeerId);
                    }
                    else
                    {
                        pageUserIds.Add(repost.OwnerPeerId);
                    }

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

                    storyReactions.Add(new TStoryReactionPublicRepost
                    {
                        PeerId = StoryHelper.CreatePeer(repost.OwnerPeerType, repost.OwnerPeerId),
                        Story = storyItem
                    });
                    break;
                }

                case ReactionItemKind.PublicForward:
                {
                    var fwdMsg = item.ForwardMessage!;
                    if (messageConverterService == null)
                    {
                        break;
                    }

                    if (fwdMsg.ToPeerType == PeerType.Channel)
                    {
                        pageChannelIds.Add(fwdMsg.OwnerPeerId);
                    }

                    storyReactions.Add(new TStoryReactionPublicForward
                    {
                        Message = messageConverterService.ToMessage(input.UserId, fwdMsg, layer: input.Layer)
                    });
                    break;
                }
            }
        }

        var userList = pageUserIds.Count == 0
            ? []
            : await userConverterService.GetUserListAsync(input, pageUserIds.ToList(), false, false, input.Layer);

        var chatList = pageChannelIds.Count == 0 || chatConverterService == null
            ? []
            : await chatConverterService.GetChannelListAsync(input, pageChannelIds.ToList(), layer: input.Layer);

        var consumed = offset + page.Count;

        return new TStoryReactionsList
        {
            Count = totalCount,
            Reactions = storyReactions,
            Users = new TVector<IUser>(userList.Cast<IUser>()),
            Chats = new TVector<IChat>(chatList),
            NextOffset = consumed < totalCount ? consumed.ToString() : null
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
        return storyAccessService.FilterVisible(reposts, viewerUserId, context);
    }

    private async Task<List<IMessageReadModel>> LoadPublicForwardMessagesAsync(long sourcePeerId, int sourceStoryId)
    {
        if (publicForwardStore == null || queryProcessor == null || messageConverterService == null)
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

    private static bool TryDescribeReaction(IReaction? reaction, out string value, out string type)
    {
        switch (reaction)
        {
            case TReactionEmoji emoji:
                value = emoji.Emoticon;
                type = "emoji";
                return true;
            case TReactionCustomEmoji customEmoji:
                value = customEmoji.DocumentId.ToString();
                type = "custom";
                return true;
            default:
                value = string.Empty;
                type = string.Empty;
                return false;
        }
    }

    private static long GetInt64(BsonValue value)
    {
        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => 0
        };
    }

    private enum ReactionItemKind
    {
        UserReaction,
        PublicForward,
        PublicRepost
    }

    private sealed record ReactionEntry(long UserId, int Date, IReaction Reaction);

    private sealed record UnifiedReactionItem(
        ReactionItemKind Kind,
        int Date,
        ReactionEntry? UserReaction,
        StoryDocument? Repost,
        IMessageReadModel? ForwardMessage);
}
