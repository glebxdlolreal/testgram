using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Stories;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Stories;

public class Track3StoriesTests
{
    private const long OwnerId = 2_400_001;
    private const long PeerUserId = 2_400_002;
    private const long ViewerUserId = 2_400_003;
    private const long BusinessBotId = 2_400_010;
    private const long ChannelId = 800_000_400_001;
    private const long RepostChannelId = 800_000_400_002;

    private static IRequestInput CreateInput(long userId = OwnerId)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.PermAuthKeyId).Returns(4001);
        input.SetupGet(x => x.AccessHashKeyId).Returns(4001);
        input.SetupGet(x => x.Layer).Returns(224);
        return input.Object;
    }

    private static async Task<TResult> InvokeAsync<TRequest, TResult>(
        IObjectHandler handler,
        IRequestInput input,
        TRequest request)
        where TRequest : IObject
    {
        var raw = await handler.HandleAsync(input, request);
        var rpc = raw.ShouldBeOfType<TRpcResult>();
        return rpc.Result.ShouldBeOfType<TResult>();
    }

    // --- 1. StoryArchiveProcessor (ExpiredNotified + updateStory push, idempotent) ---

    [RequiresMongoDbFact]
    public async Task StoryArchiveProcessor_archives_expired_stories_pushes_updateStory_and_is_idempotent()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var stories = mongo.Database.GetCollection<StoryDocument>("stories");
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Expired unpinned story (Archived=false, ExpiredNotified=false)
        await stories.InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = OwnerId,
            OwnerPeerType = StoryHelper.PeerTypeUser,
            StoryId = 1,
            Date = now - 90_000,
            ExpireDate = now - 60,
            Archived = false,
            ExpiredNotified = false,
            Pinned = false,
            Deleted = false,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 1001
        });

        // Expired pinned story -> should be archived without emitting TStoryItemDeleted push
        await stories.InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = OwnerId,
            OwnerPeerType = StoryHelper.PeerTypeUser,
            StoryId = 2,
            Date = now - 90_000,
            ExpireDate = now - 60,
            Archived = false,
            ExpiredNotified = false,
            Pinned = true,
            Deleted = false,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 1002
        });

        var pushedStories = new List<int>();
        var updatesSender = new Mock<IStoryUpdatesSender>();
        updatesSender.Setup(s => s.PushStoryUpdateAsync(It.IsAny<StoryDocument>(), It.IsAny<IUpdates>(), It.IsAny<long?>()))
            .Callback<StoryDocument, IUpdates, long?>((doc, _, _) => pushedStories.Add(doc.StoryId))
            .Returns(Task.CompletedTask);

        var processor = new StoryArchiveProcessor(
            mongo.Database,
            NullLogger<StoryArchiveProcessor>.Instance,
            updatesSender.Object);

        var firstCount = await processor.ArchiveExpiredStoriesAsync();
        firstCount.ShouldBe(2);
        pushedStories.ShouldBe([1]); // Only unpinned story pushed TStoryItemDeleted

        // Second sweep must be completely idempotent (0 processed, no duplicate pushes)
        var secondCount = await processor.ArchiveExpiredStoriesAsync();
        secondCount.ShouldBe(0);
        pushedStories.Count.ShouldBe(1);
    }

    // --- 2. GetAllStoriesHandler (real State hash -> TAllStoriesNotModified & per-peer hidden:false override) ---

    [RequiresMongoDbFact]
    public async Task GetAllStories_computes_real_State_returns_NotModified_and_honors_per_peer_unhide_override()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await mongo.Database.GetCollection<StoryDocument>("stories").InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = PeerUserId,
            OwnerPeerType = StoryHelper.PeerTypeUser,
            StoryId = 10,
            Date = now - 60,
            ExpireDate = now + 86_400,
            Archived = false,
            Deleted = false,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 5001
        });

        // Mark all stories hidden, EXCEPT explicitly unhide PeerUserId (hidden: false)
        await mongo.Database.GetCollection<BsonDocument>("story_hidden_peers").InsertManyAsync(
        [
            new BsonDocument
            {
                ["userId"] = OwnerId,
                ["peerId"] = ToggleAllStoriesHiddenHandler.AllPeersId,
                ["hidden"] = true
            },
            new BsonDocument
            {
                ["userId"] = OwnerId,
                ["peerId"] = PeerUserId,
                ["peerType"] = StoryHelper.PeerTypeUser,
                ["hidden"] = false
            }
        ]);

        var accessService = new Mock<IStoryAccessService>();
        accessService.Setup(a => a.GetViewerContextAsync(OwnerId, It.IsAny<IEnumerable<long>?>()))
            .ReturnsAsync(StoryViewerContext.Empty(OwnerId));
        accessService.Setup(a => a.FilterVisible(It.IsAny<IEnumerable<StoryDocument>>(), OwnerId, It.IsAny<StoryViewerContext>()))
            .Returns((IEnumerable<StoryDocument> docs, long _, StoryViewerContext _) => docs.ToList());

        var responseBuilder = new Mock<IStoryResponseBuilder>();
        responseBuilder.Setup(r => r.GetSentReactionsAsync(It.IsAny<IEnumerable<StoryDocument>>(), OwnerId))
            .ReturnsAsync(new Dictionary<(long, int, int), IReaction>());
        responseBuilder.Setup(r => r.BuildPeersAsync(
                It.IsAny<IRequestInput>(), It.IsAny<IEnumerable<StoryDocument>>(), It.IsAny<IEnumerable<long>?>()))
            .ReturnsAsync(new StoryPeerBundle());

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactUserIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<long>)[PeerUserId]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetChannelIdListByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<long>)[]);

        var fileRef = new Mock<IFileReferenceHelper>();
        fileRef.Setup(f => f.Create(It.IsAny<AccessHashType>(), It.IsAny<long>())).Returns([1, 2]);

        var handler = new GetAllStoriesHandler(
            mongo.Database, qp.Object, accessService.Object, responseBuilder.Object, fileRef.Object);

        // Active (non-hidden) request MUST still include PeerUserId because of hidden:false override!
        var first = await InvokeAsync<RequestGetAllStories, TAllStories>(
            handler, CreateInput(OwnerId), new RequestGetAllStories { Hidden = false, Next = false });
        first.PeerStories.ShouldHaveSingleItem();
        first.State.ShouldNotBeNullOrWhiteSpace();

        // Calling again with identical state and Next=false returns TAllStoriesNotModified!
        var notModified = await InvokeAsync<RequestGetAllStories, TAllStoriesNotModified>(
            handler, CreateInput(OwnerId), new RequestGetAllStories { Hidden = false, Next = false, State = first.State });
        notModified.State.ShouldBe(first.State);
    }

    // --- 3. GetStoryViewsListHandler & GetStoryReactionsListHandler (ForwardsFirst + PublicRepost) ---

    [RequiresMongoDbFact]
    public async Task StoryViewsList_and_ReactionsList_include_PublicRepost_and_honor_ForwardsFirst()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var stories = mongo.Database.GetCollection<StoryDocument>("stories");

        // Original channel story
        await stories.InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = ChannelId,
            OwnerPeerType = StoryHelper.PeerTypeChannel,
            StoryId = 5,
            Date = now - 600,
            ExpireDate = now + 86_400,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 6001,
            ViewsCount = 1,
            ForwardsCount = 1,
            ReactionsCount = 1
        });

        // Public repost story by RepostChannelId
        await stories.InsertOneAsync(new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = RepostChannelId,
            OwnerPeerType = StoryHelper.PeerTypeChannel,
            StoryId = 88,
            Date = now - 120,
            ExpireDate = now + 86_400,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 6002,
            FwdFromPeerId = ChannelId,
            FwdFromPeerType = StoryHelper.PeerTypeChannel,
            FwdFromStoryId = 5
        });

        // Regular view + reaction by ViewerUserId (exact camelCase field names used by story_views / story_reactions)
        await mongo.Database.GetCollection<BsonDocument>("story_views").InsertOneAsync(new BsonDocument
        {
            ["ownerPeerId"] = ChannelId,
            ["ownerPeerType"] = StoryHelper.PeerTypeChannel,
            ["storyId"] = 5,
            ["viewerUserId"] = ViewerUserId,
            ["date"] = now - 60
        });
        await mongo.Database.GetCollection<BsonDocument>("story_reactions").InsertOneAsync(new BsonDocument
        {
            ["storyOwnerPeerId"] = ChannelId,
            ["storyOwnerPeerType"] = StoryHelper.PeerTypeChannel,
            ["storyId"] = 5,
            ["userId"] = ViewerUserId,
            ["reaction"] = "🔥",
            ["type"] = "emoji",
            ["date"] = now - 60
        });

        var forwardStore = new PublicForwardStore(mongo.Database);
        await forwardStore.RecordAsync(
            new ForwardSourceKey(ForwardSourceType.Story, ChannelId, 5),
            new PublicForwardRecord(
                RepostChannelId, 88, PublicForwardIngestionSubscriber.ComputeOrderKey(now - 120, 88),
                ForwardTargetType.Story, PeerType.Channel));

        var access = new Mock<IStoryAccessService>();
        access.Setup(a => a.ResolveOwnedPeerAsync(It.IsAny<IInputPeer>(), OwnerId, StoryRight.Edit))
            .ReturnsAsync((ChannelId, StoryHelper.PeerTypeChannel));
        access.Setup(a => a.GetViewerContextAsync(OwnerId, It.IsAny<IEnumerable<long>?>()))
            .ReturnsAsync(StoryViewerContext.Empty(OwnerId));
        access.Setup(a => a.FilterVisible(It.IsAny<IEnumerable<StoryDocument>>(), OwnerId, It.IsAny<StoryViewerContext>()))
            .Returns((IEnumerable<StoryDocument> docs, long _, StoryViewerContext _) => docs.ToList());

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.GetUserListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false, It.IsAny<int>()))
            .ReturnsAsync(new List<ILayeredUser> { new TUser { Id = ViewerUserId, FirstName = "Viewer" } });

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.GetChannelListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>(), It.IsAny<int>()))
            .ReturnsAsync(new List<IChat> { new TChannel { Id = RepostChannelId, Title = "Reposter", Photo = new TChatPhotoEmpty() } });

        var fileRef = new Mock<IFileReferenceHelper>();
        fileRef.Setup(f => f.Create(It.IsAny<AccessHashType>(), It.IsAny<long>())).Returns([1, 2]);

        var viewsHandler = new GetStoryViewsListHandler(
            mongo.Database, userConverter.Object, Mock.Of<IQueryProcessor>(), access.Object,
            Mock.Of<IBlockCacheAppService>(), fileRef.Object, forwardStore, Mock.Of<IMessageConverterService>(), chatConverter.Object);

        var viewsList = await InvokeAsync<RequestGetStoryViewsList, TStoryViewsList>(
            viewsHandler, CreateInput(OwnerId), new RequestGetStoryViewsList
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                Id = 5,
                ForwardsFirst = true,
                Limit = 20
            });
        viewsList.Views.Count.ShouldBe(2);
        viewsList.Views[0].ShouldBeOfType<TStoryViewPublicRepost>().Story.ShouldBeOfType<TStoryItem>().Id.ShouldBe(88);
        viewsList.Views[1].ShouldBeOfType<TStoryView>().UserId.ShouldBe(ViewerUserId);
        viewsList.ForwardsCount.ShouldBe(1);
        viewsList.Chats.ShouldContain(c => c.Id == RepostChannelId);

        var reactionsHandler = new GetStoryReactionsListHandler(
            mongo.Database, userConverter.Object, access.Object, Mock.Of<IQueryProcessor>(),
            fileRef.Object, forwardStore, Mock.Of<IMessageConverterService>(), chatConverter.Object);

        var reactionsList = await InvokeAsync<RequestGetStoryReactionsList, TStoryReactionsList>(
            reactionsHandler, CreateInput(OwnerId), new RequestGetStoryReactionsList
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                Id = 5,
                ForwardsFirst = true,
                Limit = 20
            });
        reactionsList.Reactions.Count.ShouldBe(2);
        reactionsList.Reactions[0].ShouldBeOfType<TStoryReactionPublicRepost>().Story.ShouldBeOfType<TStoryItem>().Id.ShouldBe(88);
        reactionsList.Reactions[1].ShouldBeOfType<TStoryReaction>().PeerId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(ViewerUserId);
    }

    // --- 4. StoryAccessService business-connection story posting ---

    [RequiresMongoDbFact]
    public async Task StoryAccessService_allows_and_denies_business_connection_story_management()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var connStore = new Mock<IBusinessConnectionStore>();
        var allowRights = BusinessBotRightsItem.None with { ManageStories = true };
        var denyRights = BusinessBotRightsItem.None with { ManageStories = false };

        connStore.Setup(s => s.GetByUserAsync(OwnerId))
            .ReturnsAsync(new BusinessConnection(
                OwnerId, BusinessBotId, "conn_1",
                new BusinessRecipientsItem(false, false, false, false, false, []),
                [], allowRights, 1_700_000_000));
        connStore.Setup(s => s.GetByUserAsync(PeerUserId))
            .ReturnsAsync(new BusinessConnection(
                PeerUserId, BusinessBotId, "conn_2",
                new BusinessRecipientsItem(false, false, false, false, false, []),
                [], denyRights, 1_700_000_000));

        var service = new StoryAccessService(
            mongo.Database,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IChannelAdminRightsChecker>(),
            Mock.Of<IBlockCacheAppService>(),
            connStore.Object);

        using (BusinessConnectionScope.Enter(BusinessBotId))
        {
            // Allowed when connection is active and Rights.ManageStories == true
            var (peerId, peerType) = await service.ResolveOwnedPeerAsync(
                new TInputPeerUser { UserId = OwnerId, AccessHash = 1 },
                BusinessBotId,
                StoryRight.Post);
            peerId.ShouldBe(OwnerId);
            peerType.ShouldBe(StoryHelper.PeerTypeUser);

            // Denied when Rights.ManageStories == false
            var denied = await Should.ThrowAsync<RpcException>(() => service.ResolveOwnedPeerAsync(
                new TInputPeerUser { UserId = PeerUserId, AccessHash = 1 },
                BusinessBotId,
                StoryRight.Post));
            denied.RpcError.ErrorCode.ShouldBe(403);
        }
    }
}
