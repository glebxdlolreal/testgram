using EventFlow.Queries;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class GetFeedHandlerTests
{
    [RequiresMongoDbFact]
    public async Task Feed_limit_is_capped_at_one_hundred_and_defaults_to_fifty()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var queryLimits = new List<int>();
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetFeedMessagesPageQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetFeedMessagesPageQuery request, CancellationToken _) =>
            {
                queryLimits.Add(request.Limit);
                IReadOnlyCollection<IMessageReadModel> messages = Enumerable.Range(1, request.Limit)
                    .Select(CreatePost)
                    .ToList();
                return Task.FromResult(messages);
            });

        var messages = new Mock<IMessageConverterService>();
        messages.Setup(converter => converter.ToMessageList(It.IsAny<long>(),
                It.IsAny<IReadOnlyCollection<IMessageReadModel>>(), It.IsAny<IReadOnlyCollection<IPollReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IPollAnswerVoterReadModel>?>(), It.IsAny<IReadOnlyCollection<IUserReactionReadModel>?>()))
            .Returns((long _, IReadOnlyCollection<IMessageReadModel> models, IReadOnlyCollection<IPollReadModel>? _,
                IReadOnlyCollection<IPollAnswerVoterReadModel>? _, IReadOnlyCollection<IUserReactionReadModel>? _) =>
                models.Select(model => (IMessage)new TMessage
                {
                    Id = model.MessageId,
                    PeerId = new TPeerChannel { ChannelId = model.OwnerPeerId }
                }).ToList());

        var chats = new Mock<IChatConverterService>();
        chats.Setup(converter => converter.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(),
                It.IsAny<List<long>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync([]);
        var sources = new Mock<IFeedSources>();
        sources.Setup(service => service.ResolveAsync(42, 0, null, false))
            .ReturnsAsync((new TFeedSettings { FilterIds = [] }, (IReadOnlyCollection<long>)[10]));
        var handler = new GetFeedHandler(queries.Object, chats.Object, messages.Object, mongo.Database,
            sources.Object, Mock.Of<IFeedSettingsUpdateNotifier>());

        var cases = new[] { (Requested: 100, Expected: 100), (Requested: 250, Expected: 100), (Requested: 0, Expected: 50) };
        foreach (var testCase in cases)
        {
            var response = await handler.HandleAsync(Mock.Of<IRequestInput>(input => input.UserId == 42),
                new RequestGetFeed { Limit = testCase.Requested });
            var feed = Assert.IsType<TFeedMessages>(((TRpcResult)response).Result);
            Assert.Equal(testCase.Expected, feed.Messages.Count);
        }

        Assert.Equal(cases.Select(testCase => testCase.Expected), queryLimits);
    }

    private static IMessageReadModel CreatePost(int id)
    {
        var post = new Mock<IMessageReadModel>();
        post.SetupGet(model => model.OwnerPeerId).Returns(10);
        post.SetupGet(model => model.MessageId).Returns(id);
        post.SetupGet(model => model.Date).Returns(1_700_000_000);
        return post.Object;
    }
}
