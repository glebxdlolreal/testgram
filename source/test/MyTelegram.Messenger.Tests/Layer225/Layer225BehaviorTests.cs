using System.Reflection;
using System.Text.Json;
using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Bots;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Stats;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Bots;
using MyTelegram.Schema.Stats;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Layer225;

public class Layer225BehaviorTests
{
    [Fact]
    public void All_changed_and_added_methods_have_unique_dispatch_targets()
    {
        uint[] ids = [0xc27dfa68, 0xb8f106e3, 0x4aa83913, 0x903bcf59, 0x1782cbb1, 0xdd39316a,
            0xb2e8ba03, 0xabd59201, 0xd1b4ab14, 0x213853a3, 0x31813cd8, 0xa0b80cf8, 0xe3b7f82c,
            0x55fb0996, 0x973478b6, 0xdaecc589];
        var registrations = new ServiceCollection();
        registrations.RegisterServices(typeof(GetPollStatsHandler).Assembly);
        var selected = new ServiceCollection();
        foreach (var descriptor in registrations.Where(d => d.ServiceType == typeof(IObjectHandler)))
        {
            var type = descriptor.ImplementationType;
            var request = type?.BaseType?.GetGenericArguments().FirstOrDefault();
            if (request?.GetCustomAttribute<TlObjectAttribute>() is not { } attr || !ids.Contains(attr.ConstructorId)) continue;
            // Only dispatch metadata is exercised here; the handler bodies have separate fixtures.
            var ctor = type!.GetConstructors().Single();
            selected.AddSingleton((IObjectHandler)ctor.Invoke(new object?[ctor.GetParameters().Length]));
        }
        selected.Count.ShouldBe(ids.Length);
        using var provider = selected.BuildServiceProvider();
        var registry = new HandlerHelper(provider, NullLogger<HandlerHelper>.Instance);
        foreach (var id in ids) registry.TryGetHandler(id, out _).ShouldBeTrue(id.ToString("x8"));
    }

    [Fact]
    public async Task Expired_member_ban_does_not_override_active_default_ban()
    {
        var queries = new Mock<IQueryProcessor>();
        var member = Mock.Of<IChannelMemberReadModel>(m => m.BannedRights == (1 << 27) && m.UntilDate == 101);
        queries.Setup(q => q.ProcessAsync(new GetChannelMemberByUserIdQuery(9, 5), It.IsAny<CancellationToken>())).ReturnsAsync(member);
        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(c => c.ChannelId).Returns(9);
        await Should.ThrowAsync<RpcException>(() => BannedRightsHelper.CheckReactionsAsync(queries.Object, channel.Object, 5, 100));
        await BannedRightsHelper.CheckReactionsAsync(queries.Object, channel.Object, 5, 101);
        channel.SetupGet(c => c.DefaultBannedRights).Returns(ChatBannedRights.FromValue(1 << 27, 0));
        await Should.ThrowAsync<RpcException>(() => BannedRightsHelper.CheckReactionsAsync(queries.Object, channel.Object, 5, 101));
    }

    [Fact]
    public async Task Moderation_requires_admin_and_uses_the_chat_message_not_another_dialog()
    {
        const long group = 800000000001;
        var input = Mock.Of<IRequestInput>(i => i.UserId == 123 && i.Layer == 225);
        var chat = new TInputPeerChannel { ChannelId = group };
        var target = new TInputPeerUser { UserId = 321 };
        var channels = new Mock<IChannelAppService>(MockBehavior.Strict);
        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(c => c.AdminList).Returns([]);
        channels.Setup(c => c.GetAsync(It.Is<long?>(id => id == group))).ReturnsAsync(channel.Object);
        channels.Setup(c => c.GetAsync(group)).ReturnsAsync(channel.Object);
        channels.Setup(c => c.IsChannelMemberAsync(123, group)).ReturnsAsync(true);
        var queries = new Mock<IQueryProcessor>();
        var commands = new Mock<ICommandBus>();
        var published = new List<ICommand<MessageAggregate, MessageId, IExecutionResult>>();
        commands.Setup(c => c.PublishAsync(It.IsAny<ICommand<MessageAggregate, MessageId, IExecutionResult>>(),
                It.IsAny<CancellationToken>()))
            .Callback<ICommand<MessageAggregate, MessageId, IExecutionResult>, CancellationToken>((command, _) => published.Add(command))
            .ReturnsAsync(ExecutionResult.Success());
        var service = new ReactionModerationService(new PeerHelper(), Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(), channels.Object, new ChannelAdminRightsChecker(queries.Object, channels.Object),
            queries.Object, Mock.Of<IMongoDatabase>(), commands.Object);
        (await Should.ThrowAsync<RpcException>(() => service.RemoveAsync(input, chat, target, 8)))
            .RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");
        channel.SetupGet(c => c.CreatorId).Returns(input.UserId);
        var message = new Mock<IMessageReadModel>();
        message.SetupGet(m => m.OwnerPeerId).Returns(group);
        message.SetupGet(m => m.ToPeerType).Returns(PeerType.Channel);
        message.SetupGet(m => m.ToPeerId).Returns(group + 1);
        queries.Setup(q => q.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(group, 8), It.IsAny<CancellationToken>()))
            .ReturnsAsync(message.Object);
        await Should.ThrowAsync<RpcException>(() => service.RemoveAsync(input, chat, target, 8));
        published.ShouldBeEmpty();
        message.SetupGet(m => m.ToPeerId).Returns(group);
        await service.RemoveAsync(input, chat, target, 8);
        var command = published.Single().ShouldBeOfType<UpdateMessageReactionsCommand>();
        command.ModeratedPeer.ShouldBe(new Peer(PeerType.User, 321));
        command.RequestInfo.UserId.ShouldBe(input.UserId);
        command.Bulk.ShouldBeFalse();
    }

    [Fact]
    public void Reaction_ban_survives_both_flag_conversions()
    {
        var rights = ChatBannedRights.FromValue(1 << 27, 1234);
        rights.SendReactions.ShouldBeTrue();
        rights.EditRank.ShouldBeFalse();
        rights.ToIntValue().ShouldBe(1 << 27);
        rights.ToChatBannedRights().ShouldBeOfType<TChatBannedRights>().CalculateFlags().ShouldBe(1 << 27);
    }

    [Theory]
    [InlineData(86400, false, true)]
    [InlineData(86399, false, false)]
    [InlineData(86401, true, false)]
    public void Subscriber_age_is_measured_at_publication(int age, bool left, bool eligible)
    {
        var member = Mock.Of<IChannelMemberReadModel>(m => m.Date == 100 && m.Left == left);
        SendVoteHandler.EligibleSubscriber(member, 100 + age, 300000).ShouldBe(eligible);
    }

    [Fact]
    public async Task Statistics_dispatch_returns_real_totals_only_to_creator()
    {
        var points = PollReadModel.RecordTotal(null, 1000, 0);
        points = PollReadModel.RecordTotal(points, 2000, 1);
        points = PollReadModel.RecordTotal(points, 3000, 1);
        points = PollReadModel.RecordTotal(points, 4000, 0);
        var poll = Mock.Of<IPollReadModel>(p => p.CreatorUserId == 5 && p.VoteTimeline == points &&
            p.HideResultsUntilClose == true);
        PollResultsBuilder.CanViewStats(poll, 6).ShouldBeFalse();
        PollResultsBuilder.CanViewStats(poll, 5).ShouldBeTrue();
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(new GetPollQuery(8), It.IsAny<CancellationToken>())).ReturnsAsync(poll);
        var access = new Mock<IAiMessageAccess>();
        var peer = new TInputPeerChannel { ChannelId = 987 };
        var message = Mock.Of<IMessageReadModel>(m => m.PollId == 8);
        access.Setup(a => a.ReadAsync(It.IsAny<IRequestInput>(), peer, It.Is<IList<int>>(ids => ids.Single() == 33)))
            .ReturnsAsync((new Peer(PeerType.Channel, 987), new List<IMessageReadModel> { message }));
        using var provider = new ServiceCollection()
            .AddSingleton<IObjectHandler>(new GetPollStatsHandler(access.Object, queries.Object, new GraphBuilder(new FakeAsyncGraphStore())))
            .BuildServiceProvider();
        var registry = new HandlerHelper(provider, NullLogger<HandlerHelper>.Instance);
        registry.TryGetHandler(0xc27dfa68, out var handler).ShouldBeTrue();
        var request = new RequestGetPollStats { Peer = peer, MsgId = 33, Dark = true };
        var result = await handler!.HandleAsync(Mock.Of<IRequestInput>(i => i.Layer == 225 && i.UserId == 5), request);
        var graph = result.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TPollStats>().VotesGraph.ShouldBeOfType<TStatsGraph>();
        using var json = JsonDocument.Parse(graph.Json.Data);
        var columns = json.RootElement.GetProperty("columns");
        columns[0].EnumerateArray().Skip(1).Select(x => x.GetInt64()).ShouldBe(new long[] { 1000, 2000, 4000 });
        columns[1].EnumerateArray().Skip(1).Select(x => x.GetInt32()).ShouldBe(new[] { 0, 1, 0 });
        await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Mock.Of<IRequestInput>(i => i.Layer == 225 && i.UserId == 6), request));
    }

    [RequiresMongoDbFact]
    public async Task Managed_bot_access_is_scoped_to_manager_and_enforced_by_delivery()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long manager = 600000000001, target = manager + 1, owner = 11, friend = 12;
        var bots = mongo.Database.GetCollection<BsonDocument>("botfather-bot-state");
        await bots.InsertOneAsync(new BsonDocument { ["BotUserId"] = target, ["ManagerBotId"] = manager, ["OwnerId"] = owner });
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(u => u.Bot));
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUsersByUserIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Mock.Of<IUserReadModel>(u => u.UserId == friend)]);
        var users = new Mock<IUserConverterService>();
        users.Setup(u => u.GetUserListAsync(It.IsAny<IRequestInput>(), It.Is<List<long>>(ids => ids.Single() == friend), true, false))
            .ReturnsAsync([new TUser { Id = friend }]);
        var service = new ManagedBotAccess(mongo.Database, queries.Object, Mock.Of<IAccessHashHelper2>(), users.Object);
        using var provider = new ServiceCollection().AddSingleton(service)
            .AddSingleton<IObjectHandler, GetAccessSettingsHandler>().AddSingleton<IObjectHandler, EditAccessSettingsHandler>()
            .BuildServiceProvider();
        var registry = new HandlerHelper(provider, NullLogger<HandlerHelper>.Instance);
        registry.TryGetHandler(0x31813cd8, out var edit).ShouldBeTrue();
        registry.TryGetHandler(0x213853a3, out var get).ShouldBeTrue();
        var caller = Mock.Of<IRequestInput>(i => i.UserId == manager && i.Layer == 225);
        var bot = new TInputUser { UserId = target };
        var request = new RequestEditAccessSettings { Bot = bot, Restricted = true, AddUsers = [new TInputUser { UserId = friend }] };
        await edit!.HandleAsync(caller, request);
        await BotCommunication.CheckAccessAsync(mongo.Database, target, owner);
        await BotCommunication.CheckAccessAsync(mongo.Database, target, friend);
        await Should.ThrowAsync<RpcException>(() => BotCommunication.CheckAccessAsync(mongo.Database, target, 13));
        var result = await get!.HandleAsync(caller, new RequestGetAccessSettings { Bot = bot });
        var settings = result.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TAccessSettings>();
        settings.Restricted.ShouldBeTrue();
        settings.AddUsers!.Single().ShouldBeOfType<TUser>().Id.ShouldBe(friend);
        request.Restricted = false;
        var other = Mock.Of<IRequestInput>(i => i.UserId == manager + 3 && i.Layer == 225);
        (await Should.ThrowAsync<RpcException>(() => edit.HandleAsync(other, request))).RpcError.Message.ShouldBe("BOT_INVALID");
        await Should.ThrowAsync<RpcException>(() => BotCommunication.CheckAccessAsync(mongo.Database, target, 13));
        await edit.HandleAsync(caller, request);
        await BotCommunication.CheckAccessAsync(mongo.Database, target, 13);
    }
}
