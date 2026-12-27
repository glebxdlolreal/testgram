using EventFlow.Aggregates;
using EventFlow.Queries;
using EventFlow.ReadStores;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PeerBadges;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.PeerBadges;

public class PeerBadgeAssignmentServiceTests
{
    private const long PeerId = 2_010_001;

    [RequiresMongoDbTheory]
    [InlineData("user", "verified", "applied")]
    [InlineData("channel", "fake", "applied")]
    [InlineData("user", "fake", "failed")]
    [InlineData("channel", "verified", "failed")]
    public async Task A_request_is_applied_through_the_aggregate(string peerType, string badge, string expectedState)
    {
        using var mongo = EmbeddedMongoServer.Start();
        var requests = mongo.Database.GetCollection<BsonDocument>(PeerBadgeAssignmentService.CollectionName);
        await requests.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "request", ["peer_type"] = peerType, ["peer_id"] = PeerId, ["badge"] = badge,
            ["enabled"] = true, ["state"] = "pending"
        });

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(p => p.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>());
        queryProcessor.Setup(p => p.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IChannelReadModel>());
        queryProcessor.Setup(p => p.ProcessAsync(It.IsAny<GetContactSelfUserIdListByTargetUserIdQuery>(),
            It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var commandBus = new RecordingCommandBus();
        var channelNotifier = new Mock<IChannelUpdateNotifier>();

        await new PeerBadgeAssignmentService(mongo.Database, commandBus, queryProcessor.Object,
                Mock.Of<IUserAppService>(), channelNotifier.Object, Mock.Of<IObjectMessageSender>(),
                NullLogger<PeerBadgeAssignmentService>.Instance)
            .ProcessPendingAsync(CancellationToken.None);

        (await requests.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync())["state"].AsString
            .ShouldBe(expectedState);
        commandBus.Published.OfType<SetVerifiedCommand>().Count()
            .ShouldBe(peerType == "user" && expectedState == "applied" ? 1 : 0);
        commandBus.Published.OfType<SetFakeCommand>().Count()
            .ShouldBe(peerType == "channel" && expectedState == "applied" ? 1 : 0);
    }

    [Fact]
    public async Task The_channel_read_model_takes_the_flag_from_the_event()
    {
        var readModel = new ChannelReadModel();
        foreach (var fake in new[] { true, false })
        {
            await ((IAmReadModelFor<ChannelAggregate, ChannelId, ChannelFakeHasSetEvent>)readModel).ApplyAsync(
                Mock.Of<IReadModelContext>(),
                new DomainEvent<ChannelAggregate, ChannelId, ChannelFakeHasSetEvent>(new ChannelFakeHasSetEvent(fake),
                    global::EventFlow.Aggregates.Metadata.Empty, DateTimeOffset.UtcNow, ChannelId.Create(1), 1),
                CancellationToken.None);
            readModel.Fake.ShouldBe(fake);
        }
    }
}
