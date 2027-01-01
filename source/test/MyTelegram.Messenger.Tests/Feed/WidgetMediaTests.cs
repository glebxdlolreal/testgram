using System.IO.Compression;
using System.Text;
using EventFlow;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Services.Services;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class WidgetMediaTests
{
    [Fact]
    public async Task SaveMedia_zlib_compresses_widget_and_preserves_data_and_size()
    {
        const string html = "<html><body><h1>Layer 233 widget</h1></body></html>";
        var helper = CreateHelper(Mock.Of<IMongoDatabase>());

        var media = (TMessageMediaWidget)(await helper.SaveMediaAsync(new TInputMediaWidget
        {
            AllowQueries = true,
            Width = 320,
            Height = 180,
            Html = html,
            PublicData = "public-state",
            ChatData = "chat-state"
        }, 1001))!;

        media.CanQuery.ShouldBeTrue();
        media.Width.ShouldBe(320);
        media.Height.ShouldBe(180);
        media.PublicData.ShouldBe("public-state");
        media.PublicDataHash.ShouldNotBeNull();
        media.ChatData.ShouldBe("chat-state");
        using var input = new MemoryStream(media.Payload.ToArray());
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(zlib, Encoding.UTF8);
        (await reader.ReadToEndAsync()).ShouldBe(html);
    }

    [Fact]
    public async Task Shared_widget_can_be_reused_by_its_bot_only()
    {
        const long botId = 1002;
        const long widgetId = 99887766;
        using var mongo = Stats.EmbeddedMongoServer.Start();
        var idGenerator = new Mock<IIdGenerator>();
        idGenerator.Setup(x => x.NextLongIdAsync(IdType.BotWidgetId, botId, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(widgetId);
        var helper = CreateHelper(mongo.Database, idGenerator.Object);

        var created = (TMessageMediaWidget)(await helper.SaveMediaAsync(new TInputMediaWidget
        {
            SharedWidget = true,
            AllowQueries = true,
            Width = 240,
            Html = "<html><body>shared</body></html>",
            PublicData = "state"
        }, botId))!;
        created.WidgetId.ShouldBe(widgetId);

        var reused = (TMessageMediaWidget)(await helper.SaveMediaAsync(new TInputMediaWidgetId
        {
            WidgetId = widgetId,
            ChatData = "per-message"
        }, botId))!;
        reused.WidgetId.ShouldBe(widgetId);
        reused.Payload.ShouldBe(created.Payload);
        reused.PublicData.ShouldBe("state");
        reused.ChatData.ShouldBe("per-message");

        var otherBot = await Should.ThrowAsync<RpcException>(() => helper.SaveMediaAsync(
            new TInputMediaWidgetId { WidgetId = widgetId }, botId + 1));
        otherBot.RpcError.Message.ShouldBe("WIDGET_ID_INVALID");
    }

    private static MediaHelper CreateHelper(IMongoDatabase database, IIdGenerator? idGenerator = null)
    {
        return new MediaHelper(
            Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(),
            Mock.Of<ICacheManager<UserCacheItem>>(),
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IObjectMapper>(),
            Mock.Of<ICommandBus>(),
            NullLogger<MediaHelper>.Instance,
            Mock.Of<IFileReferenceHelper>(),
            database,
            Mock.Of<IStoryAccessService>(),
            idGenerator: idGenerator);
    }
}
