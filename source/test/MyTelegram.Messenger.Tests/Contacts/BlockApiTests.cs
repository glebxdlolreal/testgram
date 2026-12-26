using System.Reflection;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.Responses.Interfaces;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.Temp;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Photos;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Discussion;
using MyTelegram.Messenger.Services.Emoji;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.TopPeers;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Contacts;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Photos;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.Contacts;

public class BlockApiTests
{
    private const long UserA = 2_100_001;
    private const long UserB = 2_100_002;
    private const long UserC = 2_100_003;
    private const long UserD = 2_100_004;
    private const long BotId = MyTelegramConsts.BotUserInitId + 77;
    private const long ChannelId = 1_500_000_001;

    // ─────────────────────────── contacts.block & contacts.unblock ───────────────────────────

    [Fact]
    public async Task BlockHandler_story_block_preserves_main_block_false_and_pushes_to_all_sessions()
    {
        var blocks = new InMemoryBlockCache();
        var pushes = new RecordingSender();
        var peerSettings = new Mock<IPeerSettingsService>();
        var handler = CreateBlockHandler(blocks, pushes, peerSettings.Object, users: [MockUser(UserB)]);

        var result = await InvokeAsync<IBool>(handler, UserA, new RequestBlock
        {
            Id = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            MyStoriesFrom = true
        });

        result.ShouldBeOfType<TBoolTrue>();
        (await blocks.IsBlockedAsync(UserA, UserB)).ShouldBeFalse();
        (await blocks.IsBlockedMyStoriesFromAsync(UserA, UserB)).ShouldBeTrue();

        pushes.Pushes.Count.ShouldBe(1);
        pushes.Pushes[0].PeerId.ShouldBe(UserA);
        pushes.Pushes[0].ExcludeAuthKeyId.ShouldBeNull();
        var upd = pushes.Pushes[0].Updates.Updates.Single().ShouldBeOfType<TUpdatePeerBlocked>();
        upd.Blocked.ShouldBeFalse();
        upd.BlockedMyStoriesFrom.ShouldBeTrue();
        upd.PeerId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(UserB);

        peerSettings.Verify(
            p => p.PushUpdateAsync(It.IsAny<long>(), It.IsAny<Peer>(), It.IsAny<long>(), It.IsAny<int>()),
            Times.Never);
    }

    [Fact]
    public async Task BlockHandler_and_UnblockHandler_preserve_independent_blocklist_flags()
    {
        var blocks = new InMemoryBlockCache();
        var pushes = new RecordingSender();
        var peerSettings = new Mock<IPeerSettingsService>();
        var blockHandler = CreateBlockHandler(blocks, pushes, peerSettings.Object, users: [MockUser(UserB)]);
        var unblockHandler = CreateUnblockHandler(blocks, pushes, peerSettings.Object, users: [MockUser(UserB)]);

        // 1. Block for stories first.
        await InvokeAsync<IBool>(blockHandler, UserA, new RequestBlock
        {
            Id = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            MyStoriesFrom = true
        });
        // 2. Also block in main list -> BOTH flags must be true in updatePeerBlocked.
        await InvokeAsync<IBool>(blockHandler, UserA, new RequestBlock
        {
            Id = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            MyStoriesFrom = false
        });
        var bothBlocked = pushes.Pushes[^1].Updates.Updates.Single().ShouldBeOfType<TUpdatePeerBlocked>();
        bothBlocked.Blocked.ShouldBeTrue();
        bothBlocked.BlockedMyStoriesFrom.ShouldBeTrue();
        peerSettings.Verify(p => p.PushUpdateAsync(UserA, It.Is<Peer>(x => x.PeerId == UserB), 0, 222), Times.Once);

        // 3. Unblock from stories only -> Blocked stays true, BlockedMyStoriesFrom becomes false!
        await InvokeAsync<IBool>(unblockHandler, UserA, new RequestUnblock
        {
            Id = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            MyStoriesFrom = true
        });
        var afterStoryUnblock = pushes.Pushes[^1].Updates.Updates.Single().ShouldBeOfType<TUpdatePeerBlocked>();
        afterStoryUnblock.Blocked.ShouldBeTrue();
        afterStoryUnblock.BlockedMyStoriesFrom.ShouldBeFalse();

        // 4. Unblock from main -> both flags false!
        await InvokeAsync<IBool>(unblockHandler, UserA, new RequestUnblock
        {
            Id = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            MyStoriesFrom = false
        });
        var afterMainUnblock = pushes.Pushes[^1].Updates.Updates.Single().ShouldBeOfType<TUpdatePeerBlocked>();
        afterMainUnblock.Blocked.ShouldBeFalse();
        afterMainUnblock.BlockedMyStoriesFrom.ShouldBeFalse();
        pushes.Pushes[^1].ExcludeAuthKeyId.ShouldBeNull();
    }

    [Fact]
    public async Task UnblockHandler_story_only_emits_both_flags_false_and_allows_deleted_users()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, UserB, PeerType.User, myStoriesFrom: true);
        await blocks.BlockAsync(UserA, UserC, PeerType.User, myStoriesFrom: false);
        var pushes = new RecordingSender();
        var peerSettings = new Mock<IPeerSettingsService>();
        var handler = CreateUnblockHandler(blocks, pushes, peerSettings.Object,
            users: [MockUser(UserB), MockUser(UserC, isDeleted: true)]);

        await InvokeAsync<IBool>(handler, UserA, new RequestUnblock
        {
            Id = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            MyStoriesFrom = true
        });
        var storyUnblock = pushes.Pushes[0].Updates.Updates.Single().ShouldBeOfType<TUpdatePeerBlocked>();
        storyUnblock.Blocked.ShouldBeFalse();
        storyUnblock.BlockedMyStoriesFrom.ShouldBeFalse();

        // Deleted users can be unblocked cleanly without INPUT_USER_DEACTIVATED.
        var res = await InvokeAsync<IBool>(handler, UserA, new RequestUnblock
        {
            Id = new TInputPeerUser { UserId = UserC, AccessHash = 1 },
            MyStoriesFrom = false
        });
        res.ShouldBeOfType<TBoolTrue>();
        (await blocks.IsBlockedAsync(UserA, UserC)).ShouldBeFalse();
    }

    [Fact]
    public async Task BlockHandler_validates_self_system_chat_deleted_and_private_channel()
    {
        var blocks = new InMemoryBlockCache();
        var pushes = new RecordingSender();
        var privateChannel = MockChannel(ChannelId, username: null, isDeleted: false);
        var handler = CreateBlockHandler(
            blocks,
            pushes,
            Mock.Of<IPeerSettingsService>(),
            users: [MockUser(UserB, isDeleted: true), MockUser(MyTelegramConsts.NotificationServiceUserId)],
            channels: [privateChannel],
            isChannelMember: false);

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserA, new RequestBlock { Id = new TInputPeerEmpty() })))
            .RpcError.Message.ShouldBe("PEER_ID_INVALID");

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserA, new RequestBlock { Id = new TInputPeerSelf() })))
            .RpcError.Message.ShouldBe("CONTACT_ID_INVALID");

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserA, new RequestBlock { Id = new TInputPeerUser { UserId = UserA, AccessHash = 1 } })))
            .RpcError.Message.ShouldBe("CONTACT_ID_INVALID");

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserA, new RequestBlock { Id = new TInputPeerUser { UserId = MyTelegramConsts.NotificationServiceUserId, AccessHash = 1 } })))
            .RpcError.Message.ShouldBe("CONTACT_ID_INVALID");

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserA, new RequestBlock { Id = new TInputPeerChat { ChatId = 12345 } })))
            .RpcError.Message.ShouldBe("PEER_ID_INVALID");

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserA, new RequestBlock { Id = new TInputPeerUser { UserId = UserB, AccessHash = 1 } })))
            .RpcError.Message.ShouldBe("INPUT_USER_DEACTIVATED");

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserA, new RequestBlock { Id = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 } })))
            .RpcError.Message.ShouldBe("CHANNEL_PRIVATE");
    }

    // ─────────────────────────── contacts.getBlocked pagination ───────────────────────────

    [Fact]
    public async Task GetBlockedHandler_returns_BlockedSlice_on_non_zero_offset_last_page()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, UserB, PeerType.User, myStoriesFrom: false);
        await blocks.BlockAsync(UserA, UserC, PeerType.User, myStoriesFrom: false);
        await blocks.BlockAsync(UserA, UserD, PeerType.User, myStoriesFrom: false);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync((IEnumerable<long> ids) => ids.Select(id => MockUser(id)).ToList());
        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.ToUserListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(),
                It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>>(),
                It.IsAny<IReadOnlyCollection<IContactReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>>()))
            .ReturnsAsync((IRequestWithAccessHashKeyId _, IReadOnlyCollection<IUserReadModel> list,
                IReadOnlyCollection<IPhotoReadModel> _, IReadOnlyCollection<IContactReadModel> _,
                IReadOnlyCollection<IPrivacyReadModel> _) =>
                list.Select(rm => new TUser { Id = rm.UserId }).ToList());

        var handler = new GetBlockedHandler(
            blocks,
            userApp.Object,
            userConverter.Object,
            Mock.Of<IPhotoAppService>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IChatConverterService>());

        // Full fetch fits all 3 -> TBlocked.
        var full = (await InvokeAsync<IBlocked>(handler, UserA, new RequestGetBlocked { Offset = 0, Limit = 10 }))
            .ShouldBeOfType<TBlocked>();
        full.Blocked.Count.ShouldBe(3);

        // First slice (0..2 of 3) -> TBlockedSlice(Count=3).
        var page1 = (await InvokeAsync<IBlocked>(handler, UserA, new RequestGetBlocked { Offset = 0, Limit = 2 }))
            .ShouldBeOfType<TBlockedSlice>();
        page1.Count.ShouldBe(3);
        page1.Blocked.Count.ShouldBe(2);

        // Final slice with offset > 0 (2..3 of 3) MUST also be TBlockedSlice(Count=3) — not TBlocked!
        var page2 = (await InvokeAsync<IBlocked>(handler, UserA, new RequestGetBlocked { Offset = 2, Limit = 2 }))
            .ShouldBeOfType<TBlockedSlice>();
        page2.Count.ShouldBe(3);
        page2.Blocked.Count.ShouldBe(1);

        // Past-the-end offset when total > 0 -> TBlockedSlice(Count=3, Blocked=[]).
        var pastEnd = (await InvokeAsync<IBlocked>(handler, UserA, new RequestGetBlocked { Offset = 10, Limit = 2 }))
            .ShouldBeOfType<TBlockedSlice>();
        pastEnd.Count.ShouldBe(3);
        pastEnd.Blocked.Count.ShouldBe(0);
    }

    // ─────────────────────────── contacts.setBlocked ───────────────────────────

    [Fact]
    public async Task SetBlockedHandler_validates_access_hashes_preserves_other_list_and_pushes_combined_flags()
    {
        var blocks = new InMemoryBlockCache();
        // UserB is blocked in BOTH main and stories; UserC is blocked in stories only.
        await blocks.BlockAsync(UserA, UserB, PeerType.User, myStoriesFrom: false);
        await blocks.BlockAsync(UserA, UserB, PeerType.User, myStoriesFrom: true);
        await blocks.BlockAsync(UserA, UserC, PeerType.User, myStoriesFrom: true);

        var pushes = new RecordingSender();
        var peerSettings = new Mock<IPeerSettingsService>();
        var accessHash = new Mock<IAccessHashHelper2>();
        var handler = CreateSetBlockedHandler(
            blocks,
            pushes,
            peerSettings.Object,
            accessHash.Object,
            users: [MockUser(UserB), MockUser(UserC), MockUser(UserD)]);

        // Replace story blocklist with [UserD] (removes UserB and UserC from stories, adds UserD to stories).
        var result = await InvokeAsync<IBool>(handler, UserA, new RequestSetBlocked
        {
            MyStoriesFrom = true,
            Id = [new TInputPeerUser { UserId = UserD, AccessHash = 99 }],
            Limit = 2
        });
        result.ShouldBeOfType<TBoolTrue>();

        accessHash.Verify(a => a.CheckAccessHashAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IInputPeer>()), Times.Once);
        pushes.Pushes.Count.ShouldBe(1);
        pushes.Pushes[0].ExcludeAuthKeyId.ShouldBeNull();

        var updates = pushes.Pushes[0].Updates.Updates.OfType<TUpdatePeerBlocked>()
            .ToDictionary(u => ((TPeerUser)u.PeerId).UserId);
        updates.Count.ShouldBe(3);
        // UserD: added to stories, NOT in main.
        updates[UserD].Blocked.ShouldBeFalse();
        updates[UserD].BlockedMyStoriesFrom.ShouldBeTrue();
        // UserB: removed from stories, STILL in main!
        updates[UserB].Blocked.ShouldBeTrue();
        updates[UserB].BlockedMyStoriesFrom.ShouldBeFalse();
        // UserC: removed from stories, NOT in main.
        updates[UserC].Blocked.ShouldBeFalse();
        updates[UserC].BlockedMyStoriesFrom.ShouldBeFalse();

        // Clearing entire list with id=[], limit=0 (Telegram-iOS pattern).
        await InvokeAsync<IBool>(handler, UserA, new RequestSetBlocked
        {
            MyStoriesFrom = true,
            Id = [],
            Limit = 0
        });
        (await blocks.GetBlockedAsync(UserA, 0, 10, myStoriesFrom: true)).Count.ShouldBe(0);
        // Main blocklist untouched!
        (await blocks.IsBlockedAsync(UserA, UserB)).ShouldBeTrue();
    }

    // ─────────────────────────── contacts.blockFromReplies side-bug ───────────────────────────

    [Fact]
    public async Task BlockFromRepliesHandler_detaches_ReqMsgId_and_rejects_outgoing_messages()
    {
        var published = new List<StartDeleteMessagesCommand>();
        var cmdBus = new Mock<ICommandBus>();
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<StartDeleteMessagesCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<TempAggregate, TempId, IExecutionResult>, CancellationToken>((c, _) =>
                published.Add((StartDeleteMessagesCommand)c))
            .ReturnsAsync(ExecutionResult.Success());

        var incomingMsg = new Mock<IMessageReadModel>();
        incomingMsg.SetupGet(m => m.Out).Returns(false);
        incomingMsg.SetupGet(m => m.ToPeerId).Returns(MyTelegramConsts.RepliesServiceUserId);
        incomingMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        incomingMsg.SetupGet(m => m.FwdHeader).Returns(new MessageFwdHeader { FromId = new Peer(PeerType.User, UserB) });

        var outgoingMsg = new Mock<IMessageReadModel>();
        outgoingMsg.SetupGet(m => m.Out).Returns(true);
        outgoingMsg.SetupGet(m => m.ToPeerId).Returns(MyTelegramConsts.RepliesServiceUserId);
        outgoingMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.User);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(UserA, 10).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(incomingMsg.Object);
        qp.Setup(q => q.ProcessAsync(It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(UserA, 11).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(outgoingMsg.Object);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetMessageItemListToBeDeletedQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MessageItemToBeDeleted(UserA, 10, PeerType.User, MyTelegramConsts.RepliesServiceUserId)]);

        var repliesBlock = new Mock<IRepliesBlockService>();
        var handler = new BlockFromRepliesHandler(cmdBus.Object, qp.Object, Mock.Of<IMongoDatabase>(), repliesBlock.Object);

        // Outgoing message rejected.
        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IUpdates>(handler, UserA, new RequestBlockFromReplies { MsgId = 11, DeleteMessage = true })))
            .RpcError.Message.ShouldBe("MSG_ID_INVALID");

        // Incoming message with delete_message=true detaches ReqMsgId=0 and PermAuthKeyId=0 so
        // DeleteMessagesEventHandler won't emit a bogus TAffectedMessages on the caller's ReqMsgId.
        var res = await InvokeAsync<IUpdates>(handler, UserA, new RequestBlockFromReplies
        {
            MsgId = 10,
            DeleteMessage = true,
            ReportSpam = true
        });
        res.ShouldBeOfType<TUpdates>();
        repliesBlock.Verify(r => r.BlockAsync(UserA, UserB, true), Times.Once);
        published.Count.ShouldBe(1);
        published[0].RequestInfo.ReqMsgId.ShouldBe(0);
        published[0].RequestInfo.PermAuthKeyId.ShouldBe(0);
    }

    // ─────────────────────────── Side effects: Stories, Photos, Status, Typing, Invites, WebView, Scheduled ───────────────────────────

    [Fact]
    public void StoryHelper_CanViewStory_denies_blocked_viewer_even_for_public_story()
    {
        var story = new StoryDocument
        {
            OwnerPeerId = UserA,
            OwnerPeerType = StoryHelper.PeerTypeUser,
            StoryId = 1,
            PrivacyRules = [new StoryPrivacyRule { Type = StoryPrivacyRuleType.AllowAll }]
        };

        var allowedCtx = new StoryViewerContext { UserId = UserB, OwnersWhoBlockedViewer = [] };
        var blockedCtx = new StoryViewerContext { UserId = UserB, OwnersWhoBlockedViewer = [UserA] };

        StoryHelper.CanViewStory(story, UserB, allowedCtx).ShouldBeTrue();
        StoryHelper.CanViewStory(story, UserB, blockedCtx).ShouldBeFalse();
        StoryHelper.CanViewStory(story, UserA, blockedCtx).ShouldBeTrue();
    }

    [Fact]
    public async Task UserStatusUpdateNotifier_skips_blocked_contacts()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, UserB);

        var statusCache = new Mock<IUserStatusCacheAppService>();
        statusCache.Setup(s => s.GetUserStatus(UserA)).Returns(new TUserStatusOnline { Expires = 999999999 });
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactSelfUserIdListByTargetUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([UserB, UserC]);
        var pushes = new RecordingSender();

        var notifier = new UserStatusUpdateNotifier(
            statusCache.Object,
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IUserAppService>(),
            qp.Object,
            pushes,
            blocks);

        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(UserA);
        input.SetupGet(i => i.PermAuthKeyId).Returns(42L);
        await notifier.NotifyStatusChangedAsync(input.Object, UserA);

        // UserA's own other sessions + UserC receive updateUserStatus; blocked UserB does NOT.
        pushes.Pushes.Select(p => p.PeerId).ShouldContain(UserA);
        pushes.Pushes.Select(p => p.PeerId).ShouldContain(UserC);
        pushes.Pushes.Select(p => p.PeerId).ShouldNotContain(UserB);
    }

    [Fact]
    public async Task GetUserPhotosHandler_returns_empty_photos_when_blocked_by_target()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, UserB);

        var userApp = new Mock<IUserAppService>();
        var targetRm = new Mock<IUserReadModel>();
        targetRm.SetupGet(u => u.UserId).Returns(UserA);
        targetRm.SetupGet(u => u.ProfilePhotoId).Returns(100L);
        targetRm.SetupGet(u => u.FallbackPhotoId).Returns(200L);
        userApp.Setup(u => u.GetAsync(UserA)).ReturnsAsync(targetRm.Object);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.GetUserAsync(It.IsAny<IRequestWithAccessHashKeyId>(), UserA, false, false))
            .ReturnsAsync(new TUser { Id = UserA });

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputUser>(), UserB)).Returns(new Peer(PeerType.User, UserA));

        var handler = new GetUserPhotosHandler(
            Mock.Of<IQueryProcessor>(),
            userApp.Object,
            userConverter.Object,
            Mock.Of<IPhotoAppService>(),
            Mock.Of<ILayeredService<IPhotoConverter>>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            peerHelper.Object,
            blocks);

        var res = (await InvokeAsync<IPhotos>(handler, UserB, new RequestGetUserPhotos
        {
            UserId = new TInputUser { UserId = UserA, AccessHash = 1 },
            Limit = 10
        })).ShouldBeOfType<TPhotos>();

        res.Photos.ShouldBeEmpty();
    }

    [Fact]
    public async Task SetTypingHandler_throws_USER_IS_BLOCKED_and_suppresses_when_caller_blocked_peer()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, UserB);
        var pushes = new RecordingSender();
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns((IInputPeer x, long _) => x is TInputPeerUser u
                ? new Peer(PeerType.User, u.UserId)
                : new Peer(PeerType.Empty, 0));

        var handler = new SetTypingHandler(
            peerHelper.Object,
            pushes,
            blocks,
            Mock.Of<IChannelAppService>(),
            Mock.Of<IEmojiInteractionMsgIdMapper>(), Mock.Of<MyTelegram.Messenger.Services.Bots.ILiveDraftService>());

        // Blocked user B typing to A -> 403 USER_IS_BLOCKED.
        var ex = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IBool>(handler, UserB, new RequestSetTyping
            {
                Peer = new TInputPeerUser { UserId = UserA, AccessHash = 1 },
                Action = new TSendMessageTypingAction()
            }));
        ex.RpcError.ShouldBe(RpcErrors.RpcErrors403.UserIsBlocked);

        // Blocker A typing to B -> returns true silently without leaking typing update to B.
        var res = await InvokeAsync<IBool>(handler, UserA, new RequestSetTyping
        {
            Peer = new TInputPeerUser { UserId = UserB, AccessHash = 1 },
            Action = new TSendMessageTypingAction()
        });
        res.ShouldBeOfType<TBoolTrue>();
        pushes.Pushes.ShouldBeEmpty();
    }

    [Fact]
    public async Task AddChatUserHandler_rejects_blocked_both_directions()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, UserB);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(MockChannel(ChannelId, username: null, isDeleted: false));
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputUser>(), It.IsAny<long>()))
            .Returns((IInputUser u, long _) => u is TInputUser iu
                ? new Peer(PeerType.User, iu.UserId)
                : new Peer(PeerType.Empty, 0));

        var handler = new AddChatUserHandler(
            Mock.Of<ICommandBus>(),
            peerHelper.Object,
            Mock.Of<IPrivacyAppService>(),
            channelApp.Object,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IChannelAdminRightsChecker>(),
            Mock.Of<IUserAppService>(),
            blocks);

        // B tries to add A (who blocked B) -> USER_IS_BLOCKED.
        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IInvitedUsers>(handler, UserB, new RequestAddChatUser
            {
                ChatId = ChannelId,
                UserId = new TInputUser { UserId = UserA, AccessHash = 1 }
            }))).RpcError.Message.ShouldBe("USER_IS_BLOCKED");

        // A tries to add B (whom A blocked) -> YOU_BLOCKED_USER.
        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IInvitedUsers>(handler, UserA, new RequestAddChatUser
            {
                ChatId = ChannelId,
                UserId = new TInputUser { UserId = UserB, AccessHash = 1 }
            }))).RpcError.Message.ShouldBe("YOU_BLOCKED_USER");
    }

    [Fact]
    public async Task RequestWebViewHandler_throws_YOU_BLOCKED_USER_when_bot_is_blocked()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, BotId);

        var botWriteAccess = new Mock<IBotWriteAccessService>();
        botWriteAccess.Setup(s => s.ResolveValidBotAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputUser>()))
            .ReturnsAsync(MockUser(BotId, bot: true));

        var handler = new RequestWebViewHandler(
            botWriteAccess.Object,
            Mock.Of<IUserAppService>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IWebViewSessionStore>(),
            Mock.Of<ITopPeerUsageRecorder>(),
            Mock.Of<ILayeredService<IWebViewResultUrlResponseConverter>>(),
            blocks);

        (await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IWebViewResult>(handler, UserA, new RequestRequestWebView
            {
                Bot = new TInputUser { UserId = BotId, AccessHash = 1 },
                Peer = new TInputPeerUser { UserId = BotId, AccessHash = 1 }
            }))).RpcError.Message.ShouldBe("YOU_BLOCKED_USER");
    }

    [Fact]
    public async Task ScheduledMessageDispatcher_blocks_delivery_when_peer_blocked_after_scheduling()
    {
        var blocks = new InMemoryBlockCache();
        await blocks.BlockAsync(UserA, UserB);

        var store = new Mock<IScheduledMessageStore>();
        store.Setup(s => s.BuildDeleteScheduledUpdates(It.IsAny<Peer>(), It.IsAny<IReadOnlyList<int>>(), null))
            .Returns(new TUpdates { Updates = [], Users = [], Chats = [], Date = 1 });
        store.Setup(s => s.GetQueueAudienceAsync(It.IsAny<Peer>(), UserB))
            .ReturnsAsync([UserB]);

        var msgApp = new Mock<IMessageAppService>();
        var dispatcher = new ScheduledMessageDispatcher(
            store.Object,
            msgApp.Object,
            Mock.Of<IIdGenerator>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IPaidMediaService>(),
            Mock.Of<IMongoDatabase>(),
            NullLogger<ScheduledMessageDispatcher>.Instance,
            blocks);

        var doc = new ScheduledMessageDocument
        {
            Id = "sched-1",
            OwnerPeerId = UserB,
            SenderUserId = UserB,
            PeerId = UserA,
            PeerType = "User",
            ScheduledMessageId = 55,
            Item = new MessageItem(
                new Peer(PeerType.User, UserB),
                new Peer(PeerType.User, UserA),
                new Peer(PeerType.User, UserB),
                UserB,
                55,
                "hello",
                1_700_000_000,
                1L,
                true)
        };

        // Manual sendNow throws 403 USER_IS_BLOCKED.
        var manualReq = RequestInfo.Empty with { UserId = UserB, ReqMsgId = 99 };
        (await Should.ThrowAsync<RpcException>(() => dispatcher.FlushAsync([doc], manualReq)))
            .RpcError.ShouldBe(RpcErrors.RpcErrors403.UserIsBlocked);

        // Background timer flush drops the scheduled message without sending it to UserA.
        await dispatcher.FlushAsync([doc], requestInfo: null);
        msgApp.Verify(m => m.SendMessageAsync(It.IsAny<List<SendMessageInput>>()), Times.Never);
        store.Verify(s => s.DeleteAsync(It.Is<IReadOnlyList<ScheduledMessageDocument>>(docs => docs.Count == 1 && docs[0].Id == "sched-1")), Times.Once);
    }

    // ─────────────────────────── Test Helpers ───────────────────────────

    private static BlockHandler CreateBlockHandler(
        IBlockCacheAppService blocks,
        IObjectMessageSender sender,
        IPeerSettingsService peerSettings,
        IReadOnlyCollection<IUserReadModel>? users = null,
        IReadOnlyCollection<IChannelReadModel>? channels = null,
        bool isChannelMember = true)
    {
        var userMap = (users ?? []).ToDictionary(u => u.UserId);
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetAsync(It.IsAny<long?>()))
            .ReturnsAsync((long? id) => id.HasValue && userMap.TryGetValue(id.Value, out var rm) ? rm : null);

        var channelMap = (channels ?? []).ToDictionary(c => c.ChannelId);
        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetAsync(It.IsAny<long?>()))
            .ReturnsAsync((long? id) => id.HasValue && channelMap.TryGetValue(id.Value, out var rm) ? rm : null);
        channelApp.Setup(c => c.IsChannelMemberAsync(It.IsAny<long>(), It.IsAny<long>()))
            .ReturnsAsync(isChannelMember);

        return new BlockHandler(
            CreatePeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            channelApp.Object,
            blocks,
            peerSettings,
            sender);
    }

    private static UnblockHandler CreateUnblockHandler(
        IBlockCacheAppService blocks,
        IObjectMessageSender sender,
        IPeerSettingsService peerSettings,
        IReadOnlyCollection<IUserReadModel>? users = null,
        IReadOnlyCollection<IChannelReadModel>? channels = null)
    {
        var userMap = (users ?? []).ToDictionary(u => u.UserId);
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetAsync(It.IsAny<long?>()))
            .ReturnsAsync((long? id) => id.HasValue && userMap.TryGetValue(id.Value, out var rm) ? rm : null);

        var channelMap = (channels ?? []).ToDictionary(c => c.ChannelId);
        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetAsync(It.IsAny<long?>()))
            .ReturnsAsync((long? id) => id.HasValue && channelMap.TryGetValue(id.Value, out var rm) ? rm : null);

        return new UnblockHandler(
            CreatePeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            channelApp.Object,
            blocks,
            peerSettings,
            sender);
    }

    private static SetBlockedHandler CreateSetBlockedHandler(
        IBlockCacheAppService blocks,
        IObjectMessageSender sender,
        IPeerSettingsService peerSettings,
        IAccessHashHelper2 accessHashHelper,
        IReadOnlyCollection<IUserReadModel>? users = null,
        IReadOnlyCollection<IChannelReadModel>? channels = null)
    {
        var userMap = (users ?? []).ToDictionary(u => u.UserId);
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync((IEnumerable<long> ids) => ids.Where(userMap.ContainsKey).Select(id => userMap[id]).ToList());

        var channelMap = (channels ?? []).ToDictionary(c => c.ChannelId);
        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(c => c.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync((IEnumerable<long> ids) => ids.Where(channelMap.ContainsKey).Select(id => channelMap[id]).ToList());

        return new SetBlockedHandler(
            CreatePeerHelper(),
            accessHashHelper,
            userApp.Object,
            channelApp.Object,
            blocks,
            peerSettings,
            sender);
    }

    private static IPeerHelper CreatePeerHelper()
    {
        var m = new Mock<IPeerHelper>();
        m.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns((IInputPeer peer, long selfId) => peer switch
            {
                TInputPeerSelf => new Peer(PeerType.Self, selfId),
                TInputPeerUser u => new Peer(PeerType.User, u.UserId),
                TInputPeerUserFromMessage u => new Peer(PeerType.User, u.UserId),
                TInputPeerChannel c => new Peer(PeerType.Channel, c.ChannelId),
                TInputPeerChannelFromMessage c => new Peer(PeerType.Channel, c.ChannelId),
                TInputPeerChat ch => new Peer(PeerType.Chat, ch.ChatId),
                _ => new Peer(PeerType.Empty, 0)
            });
        return m.Object;
    }

    private static IUserReadModel MockUser(long userId, bool isDeleted = false, bool bot = false)
    {
        var m = new Mock<IUserReadModel>();
        m.SetupGet(u => u.UserId).Returns(userId);
        m.SetupGet(u => u.IsDeleted).Returns(isDeleted);
        m.SetupGet(u => u.Bot).Returns(bot);
        m.SetupGet(u => u.FirstName).Returns($"User{userId}");
        return m.Object;
    }

    private static IChannelReadModel MockChannel(long channelId, string? username, bool isDeleted)
    {
        var m = new Mock<IChannelReadModel>();
        m.SetupGet(c => c.ChannelId).Returns(channelId);
        m.SetupGet(c => c.UserName).Returns(username);
        m.SetupGet(c => c.IsDeleted).Returns(isDeleted);
        return m.Object;
    }

    private static async Task<TResult> InvokeAsync<TResult>(object handler, long userId, object request)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        input.SetupGet(i => i.Layer).Returns(222);
        input.SetupGet(i => i.PermAuthKeyId).Returns(42L);
        input.SetupGet(i => i.AuthKeyId).Returns(99L);
        input.SetupGet(i => i.ReqMsgId).Returns(777L);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<TResult>)method.Invoke(handler, [input.Object, request])!;
        return await task;
    }

    private sealed class RecordingSender : IObjectMessageSender
    {
        public List<(long PeerId, TUpdates Updates, long? ExcludeAuthKeyId)> Pushes { get; } = [];

        public Task PushMessageToPeerAsync<TData>(Peer peer, TData data, long? excludeAuthKeyId = null,
            long? excludeUserId = null, long? onlySendToUserId = null, long? onlySendToThisAuthKeyId = null,
            int pts = 0, int? qts = null, long globalSeqNo = 0, PushData? pushData = null,
            List<long>? excludeUserIds = null) where TData : IObject
        {
            if (data is TUpdates u)
            {
                Pushes.Add((peer.PeerId, u, excludeAuthKeyId));
            }

            return Task.CompletedTask;
        }

        public Task PushSessionMessageToAuthKeyIdAsync<TData>(long authKeyId, TData data, int pts = 0, int? qts = null, long globalSeqNo = 0) where TData : IObject => Task.CompletedTask;
        public Task SendMessageToPeerAsync<TData>(RequestInfo requestInfo, TData data) where TData : IObject => Task.CompletedTask;
        public Task SendFileDataToPeerAsync<TData>(RequestInfo requestInfo, TData data) where TData : IObject => Task.CompletedTask;
        public Task SendRpcMessageToClientAsync<TData>(RequestInfo requestInfo, TData data, int pts = 0) where TData : IObject => Task.CompletedTask;
        public Task SendRpcMessageToClientAsync<TData>(string connectionId, long tempAuthKeyId, long sessionId, long reqMsgId, TData data, int pts = 0, long permAuthKeyId = 0) where TData : IObject => Task.CompletedTask;
        public Task SendRpcMessageToClientAsync<TData>(RequestInfo requestInfo, TData data, long authKeyId, long permAuthKeyId, long userId, int pts = 0) where TData : IObject => Task.CompletedTask;
    }

    private sealed class InMemoryBlockCache : IBlockCacheAppService
    {
        private readonly Dictionary<(long Owner, PeerType Type, long Target, bool Stories), (int Date, long Order)> _store = [];
        private long _seq;

        public Task BlockAsync(long userId, long targetPeerId, PeerType targetPeerType = PeerType.User, bool myStoriesFrom = false)
        {
            if (targetPeerType == PeerType.User && userId == targetPeerId)
            {
                return Task.CompletedTask;
            }

            _store[(userId, targetPeerType, targetPeerId, myStoriesFrom)] = (1_700_000_000, ++_seq);
            return Task.CompletedTask;
        }

        public Task<BlockedPeerCachePage> GetBlockedAsync(long userId, int offset, int limit, bool myStoriesFrom = false)
        {
            var all = _store
                .Where(kv => kv.Key.Owner == userId && kv.Key.Stories == myStoriesFrom)
                .OrderByDescending(kv => kv.Value.Date)
                .ThenByDescending(kv => kv.Value.Order)
                .Select(kv => new BlockedPeerCacheItem(kv.Key.Type, kv.Key.Target, kv.Value.Date))
                .ToList();
            offset = Math.Max(0, offset);
            limit = limit <= 0 ? 100 : limit;
            return Task.FromResult(new BlockedPeerCachePage(all.Count, all.Skip(offset).Take(limit).ToList()));
        }

        public Task<bool> IsBlockedAsync(long userId, long targetPeerId)
            => Task.FromResult(_store.ContainsKey((userId, PeerType.User, targetPeerId, false)));

        public Task<bool> IsBlockedAsync(long userId, long targetPeerId, PeerType targetPeerType)
            => Task.FromResult(_store.ContainsKey((userId, targetPeerType, targetPeerId, false)));

        public Task<bool> IsBlockedMyStoriesFromAsync(long userId, long targetPeerId)
            => Task.FromResult(_store.ContainsKey((userId, PeerType.User, targetPeerId, true)));

        public Task<(bool Blocked, bool BlockedMyStoriesFrom)> GetPeerBlockStateAsync(long userId, long targetPeerId, PeerType targetPeerType = PeerType.User)
            => Task.FromResult((
                _store.ContainsKey((userId, targetPeerType, targetPeerId, false)),
                _store.ContainsKey((userId, targetPeerType, targetPeerId, true))));

        public Task<Dictionary<Peer, (bool Blocked, bool BlockedMyStoriesFrom)>> GetPeerBlockStatesAsync(long userId, IReadOnlyCollection<Peer> targetPeers)
        {
            var dict = targetPeers.Distinct().ToDictionary(
                p => p,
                p => (
                    _store.ContainsKey((userId, p.PeerType, p.PeerId, false)),
                    _store.ContainsKey((userId, p.PeerType, p.PeerId, true))));
            return Task.FromResult(dict);
        }

        public HashSet<long> GetBlockedByUserIds(long targetUserId, IReadOnlyCollection<long> ownerUserIds)
            => ownerUserIds.Where(o => _store.ContainsKey((o, PeerType.User, targetUserId, false))).ToHashSet();

        public Task UnblockAsync(long userId, long targetPeerId, PeerType targetPeerType = PeerType.User, bool myStoriesFrom = false)
        {
            _store.Remove((userId, targetPeerType, targetPeerId, myStoriesFrom));
            return Task.CompletedTask;
        }

        public Task ReplaceBlockedAsync(long userId, IReadOnlyCollection<Peer> peers, bool myStoriesFrom = false)
        {
            foreach (var key in _store.Keys.Where(k => k.Owner == userId && k.Stories == myStoriesFrom).ToList())
            {
                _store.Remove(key);
            }

            foreach (var peer in peers.DistinctBy(p => (p.PeerType, p.PeerId)))
            {
                _store[(userId, peer.PeerType, peer.PeerId, myStoriesFrom)] = (1_700_000_000, ++_seq);
            }

            return Task.CompletedTask;
        }
    }
}
