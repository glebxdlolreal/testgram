using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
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
        var service = new CommunityService(store, Mock.Of<IAccessHashHelper2>(), new PeerHelper(), null!,
            new BotOwnershipChecker(mongo.Database), queries.Object, ids.Object, objects.Object, new AppConfigHelper(),
            new RecordingObjectMessageSender(), null!);
        var created = Assert.IsType<TUpdates>(await service.CreateAsync(owner, new RequestCreate { Peer = first, Title = "Community" }));
        var id = Assert.IsType<TCommunity>(Assert.Single(created.Chats)).Id;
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
        Assert.Empty(Assert.IsType<TPeerLinkRequests>(await service.RequestsAsync(owner, page)).Requests);
    }
}
