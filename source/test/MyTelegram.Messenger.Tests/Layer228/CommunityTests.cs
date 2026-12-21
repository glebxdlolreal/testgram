using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Communities;
using MyTelegram.Messenger.Services.Folders;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Communities;
using MyTelegram.Services.Services;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Tests.Layer228;

public class CommunityTests
{
    [RedisFact]
    public async Task Cancellation_requires_the_owner_and_prevents_subsequent_import()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TESTGRAM_TEST_REDIS")!);
        var store = new RedisWebTokenAuthStore(redis);
        var token = Guid.NewGuid().ToString();
        await store.StoreAsync(token, new WebTokenAuthRecord(12, 1, 0), TimeSpan.FromMinutes(1));
        Assert.False(await store.CancelAsync(token, 13));
        Assert.True(await store.CancelAsync(token, 12));
        Assert.Null(await store.ConsumeAsync(token));
        Assert.False(await store.CancelAsync(token, 12));
    }

    [RequiresMongoDbFact]
    public async Task Legacy_links_are_migrated_and_unique_even_during_concurrent_changes()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("communities").InsertOneAsync(new BsonDocument
        {
            ["_id"] = 81L, ["CreatorId"] = 12L, ["CommunityId"] = 91L, ["Hidden"] = true, ["Date"] = 99
        });
        var store = new CommunityStore(mongo.Database);
        var row = Assert.Single(await store.LinkedAsync([81]));
        Assert.False(Assert.Single(row.Links).Visible);
        var stale = Assert.Single(await store.LinkedAsync([81]));
        await Assert.ThrowsAsync<RpcException>(() => store.SaveAsync(new Community
        {
            Id = 92, CommunityId = 92, Links = [new(81, false, 12, true, 99)]
        }, true));
        row.Links.Clear();
        await store.SaveAsync(row);
        await Assert.ThrowsAsync<RpcException>(() => store.SaveAsync(stale));
        Assert.Empty(await store.LinkedAsync([81]));
    }

    [RequiresMongoDbFact]
    public async Task Android_profile_refresh_keeps_links_across_participants_and_history_and_clears_them_on_unlink()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var store = new CommunityStore(mongo.Database);
        await store.SaveAsync(new Community
        {
            Id = 91, CommunityId = 91, CreatorId = 11, Date = 10,
            Links = [new(81, false, 11, true, 10), new(82, false, 11, false, 10), new(83, true, 11, true, 10)],
            Bans = [new(33, 11, [81], 45)]
        }, true);
        var owner = Mock.Of<IRequestInput>(i => i.UserId == 11 && i.Layer == 237);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(), default))
            .ReturnsAsync([Mock.Of<IChannelMemberReadModel>(m => m.ChannelId == 81)]);
        var service = new CommunityService(store, Mock.Of<IAccessHashHelper2>(), new PeerHelper(), null!, null!,
            queries.Object, null!, null!, null!, new RecordingObjectMessageSender(), null!, Mock.Of<IMessageAppService>());
        var full = new Schema.Messages.TChatFull
        {
            FullChat = new TChannelFull { Id = 81 }, Chats = [new TChannel { Id = 81 }], Users = []
        };
        await service.DecorateFullChannelAsync(owner, full);
        Assert.Equal(91, Assert.Single(full.Chats.OfType<TCommunity>()).Id);
        Assert.Equal(91, Assert.Single(full.Chats.OfType<TChannel>()).LinkedCommunityId);

        var roster = new Schema.Channels.TChannelParticipants
        {
            Participants = [], Chats = [new TChannel { Id = 81 }, new TChannel { Id = 82 }],
            Users = [new TUser { Id = 83, Bot = true }]
        };
        await store.ApplyAsync(22, roster);
        Assert.Equal(91, Assert.IsType<TChannel>(roster.Chats[0]).LinkedCommunityId);
        Assert.Null(Assert.IsType<TChannel>(roster.Chats[1]).LinkedCommunityId);
        Assert.Equal(91, Assert.IsType<TUser>(roster.Users[0]).LinkedCommunityId);
        await store.ApplyAsync(33, roster);
        Assert.Null(Assert.IsType<TChannel>(roster.Chats[0]).LinkedCommunityId);
        Assert.Null(Assert.IsType<TUser>(roster.Users[0]).LinkedCommunityId);

        var chat = new TChannel { Id = 81 };
        var history = new Schema.Messages.TChannelMessages { Chats = [chat], Messages = [], Topics = [], Users = [] };
        await store.ApplyAsync(11, history);
        Assert.Equal(91, chat.LinkedCommunityId);
        var unlink = new RequestTogglePeerLink
        {
            Community = new TInputChannel { ChannelId = 91 }, Peer = new TInputPeerChannel { ChannelId = 81 },
            Visible = true, Deleted = true
        };
        await service.LinkAsync(owner, unlink);
        await store.ApplyAsync(11, history);
        Assert.Null(chat.LinkedCommunityId);
    }

    [RequiresMongoDbFact]
    public async Task Dialog_refresh_and_member_lists_use_the_community_not_a_channel_with_the_same_id()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var store = new CommunityStore(mongo.Database);
        var input = Mock.Of<IRequestInput>(i => i.UserId == 11);
        var viewer = Mock.Of<IRequestInput>(i => i.UserId == 22);
        var row = new Community
        {
            Id = 91, CommunityId = 91, CreatorId = 11, Date = 10, Collapsed = [11],
            Links = [new(81, false, 11, true, 10), new(82, false, 11, false, 10)],
            Bans = [new(33, 11, [81], 45)]
        };
        await store.SaveAsync(row, true);
        static BsonDocument Member(long chat, int user, bool left = false) => new()
        {
            ["ChannelId"] = chat, ["UserId"] = user, ["Date"] = 21, ["Left"] = left, ["Kicked"] = false
        };
        await mongo.Database.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel").InsertManyAsync(
            [Member(81, 11), Member(81, 22), Member(82, 22), Member(81, 33), Member(82, 44, true), Member(83, 55)]);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(), default))
            .ReturnsAsync([Mock.Of<IChannelMemberReadModel>(m => m.ChannelId == 81)]);
        var objects = new Mock<IChatlistPeerObjectsResolver>();
        objects.Setup(o => o.ResolveAsync(It.IsAny<IRequestInput>(), It.IsAny<IReadOnlyCollection<Peer>>()))
            .ReturnsAsync((new TVector<IChat>(), new TVector<IUser>()));
        var service = new CommunityService(store, Mock.Of<IAccessHashHelper2>(), new PeerHelper(), null!, null!,
            queries.Object, null!, objects.Object, null!, null!, null!, Mock.Of<IMessageAppService>());
        TVector<IChat> chats = [new TChannel { Id = 81 }, new TChannel { Id = 82 }];
        TVector<IDialog> dialogs = [new TDialog { Peer = new TPeerChannel { ChannelId = 81 } }];
        await service.AddDialogsAsync(input, dialogs, chats, []);
        Assert.Equal(91, Assert.IsType<TDialogCommunity>(dialogs[1]).CommunityId);
        Assert.True(Assert.Single(chats.OfType<TCommunity>()).CollapsedInDialogs);
        Assert.All(chats.OfType<TChannel>(), c => Assert.Equal(91, c.LinkedCommunityId));
        chats = [new TChannel { Id = 81 }, new TChannel { Id = 82 }];
        dialogs = [];
        await service.AddDialogsAsync(viewer, dialogs, chats, []);
        Assert.Empty(dialogs);
        Assert.Null(Assert.IsType<TChannel>(chats[1]).LinkedCommunityId);
        Assert.False(Assert.Single(chats.OfType<TCommunity>()).CollapsedInDialogs);

        var target = new TInputChannel { ChannelId = 91 };
        var self = await service.ParticipantAsync(input, new Schema.Channels.RequestGetParticipant
            { Channel = target, Participant = new TInputPeerSelf() });
        Assert.Equal(11, Assert.IsType<TChannelParticipantCreator>(self!.Participant).UserId);
        var list = new Schema.Channels.RequestGetParticipants { Channel = target, Filter = new TChannelParticipantsRecent(), Limit = 1, Offset = 1 };
        await Assert.ThrowsAsync<RpcException>(() => service.ParticipantsAsync(viewer, list));
        var page = Assert.IsType<Schema.Channels.TChannelParticipants>(await service.ParticipantsAsync(input, list));
        Assert.Equal(2, page.Count);
        Assert.Equal(22, Assert.IsType<TChannelParticipant>(Assert.Single(page.Participants)).UserId);
        list.Offset = 0;
        list.Filter = new TChannelParticipantsKicked { Q = "" };
        var banned = Assert.IsType<Schema.Channels.TChannelParticipants>(await service.ParticipantsAsync(input, list));
        Assert.Equal(45, Assert.IsType<TChannelParticipantBanned>(Assert.Single(banned.Participants)).Date);
        list.Filter = new TChannelParticipantsAdmins();
        list.Hash = 11;
        Assert.IsType<Schema.Channels.TChannelParticipantsNotModified>(await service.ParticipantsAsync(input, list));
    }

    [RequiresMongoDbFact]
    public async Task Requests_are_private_and_approval_visibility_membership_and_ban_are_enforced()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var store = new CommunityStore(mongo.Database);
        var owner = Mock.Of<IRequestInput>(x => x.UserId == 11);
        var other = Mock.Of<IRequestInput>(x => x.UserId == 22);
        var third = Mock.Of<IRequestInput>(x => x.UserId == 33);
        var ids = new Mock<IIdGenerator>();
        ids.Setup(i => i.NextLongIdAsync(IdType.ChannelId, 0, 1, default)).ReturnsAsync(800000000099);
        var queries = new Mock<IQueryProcessor>();
        var first = new TInputPeerChannel { ChannelId = 800000000001 };
        var second = new TInputPeerChannel { ChannelId = 800000000002 };
        var participant = new TInputPeerUser { UserId = 22 };
        var channel = Mock.Of<IChannelReadModel>(c => c.ChannelId == second.ChannelId && c.CreatorId == 22);
        queries.Setup(q => q.ProcessAsync(new GetChannelByIdQuery(first.ChannelId), default))
            .ReturnsAsync(Mock.Of<IChannelReadModel>(c => c.CreatorId == 11));
        queries.Setup(q => q.ProcessAsync(new GetChannelByIdQuery(second.ChannelId), default)).ReturnsAsync(channel);
        queries.Setup(q => q.ProcessAsync(new GetUserByIdQuery(22), default)).ReturnsAsync(Mock.Of<IUserReadModel>());
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByChannelIdListQuery>(), default)).ReturnsAsync([channel]);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetAllJoinedChannelIdListQuery>(), default)).ReturnsAsync([second.ChannelId]);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(), default))
            .ReturnsAsync((GetChannelMemberListByChannelIdListQuery q, CancellationToken _) =>
                q.ChannelIdList.Where(id => id == second.ChannelId).Select(id => Mock.Of<IChannelMemberReadModel>(m => m.ChannelId == id)).ToList());
        var objects = new Mock<IChatlistPeerObjectsResolver>();
        objects.Setup(o => o.ResolveAsync(It.IsAny<IRequestInput>(), It.IsAny<IReadOnlyCollection<Peer>>()))
            .ReturnsAsync((new TVector<IChat>(), new TVector<IUser>()));
        var announcements = new List<SendMessageInput>();
        var messages = new Mock<IMessageAppService>();
        messages.Setup(m => m.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(announcements.AddRange).Returns(Task.CompletedTask);
        var service = new CommunityService(store, Mock.Of<IAccessHashHelper2>(), new PeerHelper(), null!,
            new BotOwnershipChecker(mongo.Database), queries.Object, ids.Object, objects.Object, new AppConfigHelper(),
            new RecordingObjectMessageSender(), null!, messages.Object);
        var created = Assert.IsType<TUpdates>(await service.CreateAsync(owner, new RequestCreate { Peer = first, Title = "Community" }));
        var id = Assert.Single(created.Chats.OfType<TCommunity>()).Id;
        Assert.Equal(id, Assert.IsType<TUpdateChannel>(Assert.Single(created.Updates)).ChannelId);
        Assert.True(id > 1000000000000);
        var community = new TInputChannel { ChannelId = id };
        var link = new RequestTogglePeerLink { Peer = second, Community = community, Hidden = true };
        await Assert.ThrowsAsync<RpcException>(() => service.LinkAsync(other, link));
        var page = new RequestGetPeerLinkRequests { Community = community, Offset = "", Limit = 1 };
        Assert.Single(Assert.IsType<TPeerLinkRequests>(await service.RequestsAsync(other, page)).Requests);
        Assert.Empty(Assert.IsType<TPeerLinkRequests>(await service.RequestsAsync(third, page)).Requests);
        await Assert.ThrowsAsync<RpcException>(() => service.ApproveAsync(third, community, null, false));
        await service.ApproveAsync(owner, community, second, false);
        Assert.Empty(await service.SearchChannelsAsync(other, community));
        link.Hidden = false;
        link.Visible = true;
        await service.LinkAsync(owner, link);
        Assert.Equal(second.ChannelId, Assert.Single(await service.SearchChannelsAsync(other, community)));
        await service.CollapseAsync(other, new RequestToggleCommunityCollapsedInDialogs { Community = community, Collapsed = true });
        var joined = Assert.IsType<Schema.Messages.TChats>(await service.GetJoinedAsync(other));
        Assert.True(Assert.IsType<TCommunity>(Assert.Single(joined.Chats)).CollapsedInDialogs);
        var info = Assert.IsType<TParticipantJoinedChats>(await service.ParticipantChatsAsync(owner,
            new RequestGetParticipantJoinedChats { Community = community, Participant = participant }));
        Assert.Equal(second.ChannelId, Assert.Single(info.CreatorChatIds));
        Assert.Empty(info.JoinedChatIds);
        var ban = new RequestToggleParticipantBanned { Community = community, Participant = participant };
        await service.BanAsync(owner, ban);
        await Assert.ThrowsAsync<RpcException>(() => store.CheckJoinAsync(first.ChannelId, 22));
        Assert.Empty(await store.LinkedAsync([second.ChannelId]));
        ban.Unban = true;
        await service.BanAsync(owner, ban);
        await store.CheckJoinAsync(first.ChannelId, 22);
        await Assert.ThrowsAsync<RpcException>(() => service.LinkAsync(other, link));
        await service.ApproveAsync(owner, community, null, true);
        Assert.Equal(new[] { first.ChannelId, second.ChannelId, second.ChannelId },
            announcements.Select(m => m.ToPeer.PeerId));
        Assert.Equal(new long?[] { id, id, null },
            announcements.Select(m => Assert.IsType<TMessageActionChangeCommunity>(m.MessageAction).CommunityId));
        Assert.All(announcements, m =>
        {
            Assert.Equal(11, m.SenderUserId);
            Assert.Equal(0, m.RequestInfo.ReqMsgId);
            Assert.Equal(SendMessageType.MessageService, m.SendMessageType);
        });
        Assert.Empty(Assert.IsType<TPeerLinkRequests>(await service.RequestsAsync(owner, page)).Requests);
    }
}
