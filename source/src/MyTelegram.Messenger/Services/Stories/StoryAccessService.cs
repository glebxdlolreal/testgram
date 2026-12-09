using MongoDB.Driver;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Stories;

/// <summary>
/// Single place where story access is decided.
/// <para>
/// Every mutating stories.* handler must resolve its target peer through
/// <see cref="ResolveOwnedPeerAsync"/>: <see cref="StoryHelper.ResolvePeer"/> alone trusts whatever peer
/// the client sent, which would let a caller post, edit or delete stories as another peer.
/// </para>
/// </summary>
public class StoryAccessService(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IBlockCacheAppService blockCacheAppService,
    IBusinessConnectionStore? businessConnectionStore = null)
    : IStoryAccessService, ITransientDependency
{
    private readonly IMongoCollection<CloseFriendDocument> _closeFriendCollection =
        mongoDatabase.GetCollection<CloseFriendDocument>("close_friends");
    private readonly IMongoCollection<StoryStealthDocument> _stealthCollection =
        mongoDatabase.GetCollection<StoryStealthDocument>("story_stealth_modes");

    public async Task<(long peerId, int peerType)> ResolveOwnedPeerAsync(
        IInputPeer? peer,
        long userId,
        StoryRight right)
    {
        var (peerId, peerType) = StoryHelper.ResolvePeer(peer, userId);

        switch (peerType)
        {
            case StoryHelper.PeerTypeUser:
                if (BusinessConnectionScope.CurrentBotId is { } businessBotId)
                {
                    await EnsureBusinessBotCanManageStoriesAsync(peerId, businessBotId);
                    break;
                }

                if (peerId != userId)
                {
                    // Also allow a connected business bot invoking directly on behalf of a business account
                    // if it has an active business connection with ManageStories rights.
                    var callerUser = await userAppService.GetAsync((long?)userId);
                    if (callerUser is { Bot: true, BotBusiness: true } &&
                        await HasBusinessManageStoriesRightAsync(peerId, userId))
                    {
                        break;
                    }

                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }
                break;

            case StoryHelper.PeerTypeChannel:
                // HasChatAdminRightAsync resolves the channel with the throwing overload, so validate
                // existence first to surface a proper RPC error instead of an ArgumentException.
                var postChannel = await channelAppService.GetAsync((long?)peerId);
                if (postChannel == null || postChannel.IsDeleted)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                await channelAdminRightsChecker.CheckAdminRightAsync(
                    peerId,
                    userId,
                    RightSelector(right));
                break;

            default:
                // Basic groups cannot own stories.
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                break;
        }

        return (peerId, peerType);
    }

    public async Task<bool> CanActAsPeerAsync(long peerId, int peerType, long userId, StoryRight right)
    {
        if (peerType == StoryHelper.PeerTypeUser)
        {
            if (BusinessConnectionScope.CurrentBotId is { } businessBotId)
            {
                return await HasBusinessManageStoriesRightAsync(peerId, businessBotId);
            }

            if (peerId == userId)
            {
                return true;
            }

            return await HasBusinessManageStoriesRightAsync(peerId, userId);
        }

        return peerType switch
        {
            StoryHelper.PeerTypeChannel => await channelAdminRightsChecker.HasChatAdminRightAsync(
                peerId, userId, RightSelector(right)),
            _ => false
        };
    }

    private async Task EnsureBusinessBotCanManageStoriesAsync(long ownerUserId, long botId)
    {
        if (!await HasBusinessManageStoriesRightAsync(ownerUserId, botId))
        {
            RpcErrors.RpcErrors403.BotAccessForbidden.ThrowRpcError();
        }
    }

    private async Task<bool> HasBusinessManageStoriesRightAsync(long ownerUserId, long botId)
    {
        if (businessConnectionStore != null)
        {
            var conn = await businessConnectionStore.GetByUserAsync(ownerUserId);
            return conn != null && conn.BotId == botId && conn.Rights.ManageStories;
        }

        var doc = await mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("connected_business_bots")
            .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("UserId", ownerUserId) &
                  Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("BotId", botId))
            .FirstOrDefaultAsync();
        if (doc == null || !doc.TryGetValue("Rights", out var rightsVal) || !rightsVal.IsBsonDocument)
        {
            return false;
        }

        var rights = rightsVal.AsBsonDocument;
        return rights.TryGetValue("ManageStories", out var ms) && ms.IsBoolean && ms.AsBoolean;
    }

    public async Task<(long peerId, int peerType)> ResolveReadablePeerAsync(IInputPeer? peer, long userId)
    {
        var (peerId, peerType) = StoryHelper.ResolvePeer(peer, userId);

        switch (peerType)
        {
            case StoryHelper.PeerTypeUser:
                if (peerId != userId)
                {
                    var userReadModel = await userAppService.GetAsync((long?)peerId);
                    if (userReadModel == null)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }
                break;

            case StoryHelper.PeerTypeChannel:
                var channelReadModel = await channelAppService.GetAsync((long?)peerId);
                if (channelReadModel == null || channelReadModel.IsDeleted)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                // StoryHelper.CanViewStory short-circuits to true for every non-user owner, so this is
                // the only gate on channel stories. Without it, any user could read a private channel's
                // stories — including downloadable media — by guessing its (sequential) channel id.
                // Public channels stay readable by anyone, matching the joinability rule used for stats.
                if (string.IsNullOrEmpty(channelReadModel!.UserName)
                    && !await channelAppService.IsChannelMemberAsync(userId, channelReadModel.ChannelId))
                {
                    RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
                }
                break;

            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                break;
        }

        return (peerId, peerType);
    }

    public async Task<StoryViewerContext> GetViewerContextAsync(long userId, IEnumerable<long>? ownerUserIds = null)
    {
        var userReadModel = await userAppService.GetAsync((long?)userId);
        var stealth = await _stealthCollection.Find(p => p.UserId == userId).FirstOrDefaultAsync();

        var owners = ownerUserIds?.Where(id => id > 0 && id != userId).Distinct().ToList() ?? [];

        if (owners.Count == 0)
        {
            return new StoryViewerContext
            {
                UserId = userId,
                IsPremium = userReadModel?.Premium ?? false,
                IsBot = userReadModel?.Bot ?? false,
                StealthMode = stealth
            };
        }

        // "Contacts only" refers to the story owner's contact list, so look for contact rows where the
        // owner is the self side and the viewer is the target.
        var ownersWithViewerAsContact = await queryProcessor.ProcessAsync(
            new GetContactUserIdListByTargetUserIdListQuery(userId, owners));

        var closeFriendDocs = await _closeFriendCollection
            .Find(Builders<CloseFriendDocument>.Filter.In(p => p.SelfUserId, owners))
            .ToListAsync();

        var ownersWithViewerAsCloseFriend = closeFriendDocs
            .Where(d => d.UserIds.Contains(userId))
            .Select(d => d.SelfUserId)
            .ToHashSet();

        // Both main blocklist and story blocklist prevent a peer from viewing the owner's stories.
        // See https://corefork.telegram.org/api/block
        var ownersWhoBlockedViewer =
            await blockCacheAppService.GetBlockedByUserIdsAsync(userId, owners, includeMyStoriesFrom: true) ?? [];

        return new StoryViewerContext
        {
            UserId = userId,
            IsPremium = userReadModel?.Premium ?? false,
            IsBot = userReadModel?.Bot ?? false,
            OwnersWhoHaveViewerAsContact = ownersWithViewerAsContact.ToHashSet(),
            OwnersWhoHaveViewerAsCloseFriend = ownersWithViewerAsCloseFriend,
            OwnersWhoBlockedViewer = ownersWhoBlockedViewer,
            StealthMode = stealth
        };
    }

    public List<StoryDocument> FilterVisible(
        IEnumerable<StoryDocument> stories,
        long userId,
        StoryViewerContext context)
    {
        return stories.Where(story => StoryHelper.CanViewStory(story, userId, context)).ToList();
    }

    private static Func<ChatAdminRights, bool> RightSelector(StoryRight right)
    {
        return right switch
        {
            StoryRight.Post => rights => rights.PostStories,
            StoryRight.Edit => rights => rights.EditStories,
            StoryRight.Delete => rights => rights.DeleteStories,
            _ => rights => rights.PostStories
        };
    }
}
