using EventFlow.Queries;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;
using Moq;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class FeedHiddenChannelsTests
{
    [Fact]
    public async Task Second_get_hidden_channels_call_does_not_repeat_cleanup()
    {
        var userId = Random.Shared.NextInt64(1, long.MaxValue);
        var store = new Mock<IFeedHiddenChannelsStore>();
        store.Setup(s => s.GetPageAsync(userId, It.IsAny<long?>(), It.IsAny<long?>(), 100, null, default))
            .ReturnsAsync((long _, long? afterDate, long? _, int _, IReadOnlyCollection<long>? _, CancellationToken _) =>
                afterDate.HasValue ? [] : [(200L, 1L)]);
        store.Setup(s => s.GetPageAsync(userId, It.IsAny<long?>(), It.IsAny<long?>(), 2, null, default))
            .ReturnsAsync(Array.Empty<(long ChannelId, long HiddenAt)>());
        store.Setup(s => s.CountAsync(userId, null, default)).ReturnsAsync(0);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByChannelIdListQuery>(), default))
            .ReturnsAsync(Array.Empty<IChannelReadModel>());
        var handler = new GetHiddenChannelsHandler(store.Object, queries.Object, Mock.Of<IChatConverterService>());
        var input = Mock.Of<IRequestInput>(request => request.UserId == userId);

        await handler.HandleAsync(input, new RequestGetHiddenChannels());
        await handler.HandleAsync(input, new RequestGetHiddenChannels());

        store.Verify(s => s.RemoveAsync(userId, It.Is<IReadOnlyCollection<long>>(ids => ids.Contains(200)), default),
            Times.Once);
    }
}
