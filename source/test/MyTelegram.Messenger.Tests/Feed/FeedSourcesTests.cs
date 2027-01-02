using EventFlow.Queries;
using Moq;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Queries;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class FeedSourcesTests
{
    [Fact]
    public async Task Hidden_channels_are_excluded_only_when_requested()
    {
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetAllJoinedChannelIdListQuery>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([10L, 20L]);
        var hidden = new Mock<IFeedHiddenChannelsStore>();
        hidden.Setup(store => store.GetHiddenIdsAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync([10L]);
        var settings = new Mock<IFeedSettingsStore>();
        settings.Setup(store => store.GetAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TFeedSettings { FilterIds = [] });
        var sources = new FeedSources(queries.Object, settings.Object, hidden.Object);

        var chronological = await sources.ResolveAsync(42, 0, null);
        var forYou = await sources.ResolveAsync(42, 0, null, excludeHidden: true);

        Assert.Equal([10L, 20L], chronological.Channels.Order());
        Assert.Equal([20L], forYou.Channels);
        hidden.Verify(store => store.GetHiddenIdsAsync(42, It.IsAny<CancellationToken>()), Times.Once);
    }
}
