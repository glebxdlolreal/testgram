using EventFlow.Queries;
using Moq;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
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
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetInNewsChannelIdListQuery>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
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

    [Fact]
    public async Task In_news_channel_is_kept_when_archive_is_excluded()
    {
        var sources = CreateSources([10, 20], [10], new TFeedSettings
        {
            ExcludeArchive = true,
            FilterIds = []
        }, (1, [10]));

        var result = await sources.ResolveAsync(42, 0, null);

        Assert.Equal([10L, 20L], result.Channels.Order());
    }

    [Fact]
    public async Task In_news_channel_is_kept_when_its_folder_is_not_selected()
    {
        var sources = CreateSources([10, 20], [10], new TFeedSettings
        {
            FilterIds = [2]
        }, (2, [20]));

        var result = await sources.ResolveAsync(42, 0, null);

        Assert.Equal([10L, 20L], result.Channels.Order());
    }

    [Fact]
    public async Task In_news_channel_is_not_restored_after_leaving()
    {
        var sources = CreateSources([20], [10], new TFeedSettings
        {
            FilterIds = [2]
        }, (2, [20]));

        var result = await sources.ResolveAsync(42, 0, null);

        Assert.Equal([20L], result.Channels);
    }

    [Fact]
    public async Task In_news_channel_is_kept_when_hidden_from_for_you()
    {
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetAllJoinedChannelIdListQuery>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([10L]);
        queries.Setup(query => query.ProcessAsync(
                It.Is<GetInNewsChannelIdListQuery>(q => q.CollectionName == EditChannelNewsHandler.CollectionName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([10L]);
        var hidden = new Mock<IFeedHiddenChannelsStore>();
        hidden.Setup(store => store.GetHiddenIdsAsync(42, It.IsAny<CancellationToken>())).ReturnsAsync([10L]);
        var settings = new Mock<IFeedSettingsStore>();
        settings.Setup(store => store.GetAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TFeedSettings { FilterIds = [] });
        var sources = new FeedSources(queries.Object, settings.Object, hidden.Object);

        var result = await sources.ResolveAsync(42, 0, null, excludeHidden: true);

        Assert.Equal([10L], result.Channels);
    }

    [Fact]
    public async Task Channel_without_in_news_is_not_restored_by_archive_filter()
    {
        var sources = CreateSources([10, 20], [], new TFeedSettings
        {
            ExcludeArchive = true,
            FilterIds = []
        }, (1, [10]));

        var result = await sources.ResolveAsync(42, 0, null);

        Assert.Equal([20L], result.Channels);
    }

    private static FeedSources CreateSources(
        IReadOnlyCollection<long> joined,
        IReadOnlyCollection<long> inNews,
        TFeedSettings currentSettings,
        params (int FolderId, long[] ChannelIds)[] folders)
    {
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetAllJoinedChannelIdListQuery>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(joined);
        queries.Setup(query => query.ProcessAsync(
                It.Is<GetInNewsChannelIdListQuery>(q => q.UserId == 42 &&
                    q.CollectionName == EditChannelNewsHandler.CollectionName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(inNews);
        queries.Setup(query => query.ProcessAsync(It.IsAny<GetDialogsQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetDialogsQuery request, CancellationToken _) => Task.FromResult<IReadOnlyCollection<IDialogReadModel>>(
                folders.FirstOrDefault(folder => folder.FolderId == request.FolderId).ChannelIds?
                    .Select(ChannelDialog).ToArray() ?? []));

        var settings = new Mock<IFeedSettingsStore>();
        settings.Setup(store => store.GetAsync(42, It.IsAny<CancellationToken>())).ReturnsAsync(currentSettings);
        var hidden = new Mock<IFeedHiddenChannelsStore>();
        return new FeedSources(queries.Object, settings.Object, hidden.Object);
    }

    private static IDialogReadModel ChannelDialog(long channelId)
    {
        var dialog = new Mock<IDialogReadModel>();
        dialog.SetupGet(model => model.ToPeerType).Returns(PeerType.Channel);
        dialog.SetupGet(model => model.ToPeerId).Returns(channelId);
        return dialog.Object;
    }
}
