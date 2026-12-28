using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Services.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Entities;
using StackExchange.Redis;
using SendCommand = MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral.SendMessageHandler;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;

using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;
using MyTelegram.Schema.Ephemeral;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyTelegram.Messenger.Tests.Layer229;

public sealed class WelcomeMessagesTests
{
    [Fact]
    public void Welcome_right_survives_domain_and_bot_roundtrips()
    {
        var right = new ChatAdminRights(1 << 20);
        Assert.True(right.ManageWelcomeMessages);
        Assert.False(right.HasNoRights());
        Assert.True(ChatAdminRights.GetCreatorRights().GetFlags()[20]);
        var tl = new TChatAdminRights { ManageWelcomeMessages = true };
        var restored = BotDefaultAdminRights.FromDocument(BotDefaultAdminRights.ToDocument(tl));
        Assert.Equal(1 << 20, restored.CalculateFlags());
    }

    [RedisFact]
    public async Task Templates_are_admin_only_versioned_and_delivered_privately_on_join()
    {
        using var mongo = EmbeddedMongoServer.Start();
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TESTGRAM_TEST_REDIS")!);
        var chat = Random.Shared.NextInt64(800000000101, 800000099999);
        const long owner = 2256001, viewer = 2256002;
        var input = Mock.Of<IRequestInput>(x => x.UserId == owner && x.Layer == 229);
        var other = Mock.Of<IRequestInput>(x => x.UserId == viewer && x.Layer == 229);
        var peer = new TInputPeerChannel { ChannelId = chat };
        var queries = new Mock<IQueryProcessor>();
        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(c => c.CreatorId).Returns(owner);
        channel.SetupGet(c => c.AdminList).Returns([]);
        queries.Setup(q => q.ProcessAsync(new GetChannelByIdQuery(chat), It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        var entities = new Mock<IMessageEntityService>();
        entities.Setup(x => x.ProcessAsync(It.IsAny<string>(), null, It.IsAny<Peer>(), null)).ReturnsAsync(MessageEntityProcessingResult.Empty);
        var sender = new RecordingObjectMessageSender();
        using var config = new AppConfigHelper();
        var store = new EphemeralStore(redis, Mock.Of<MyTelegram.Domain.Shared.IMessageEncryptionHelper>());
        var service = new EphemeralService(queries.Object, new PeerHelper(), Mock.Of<IAccessHashHelper2>(), null!,
            null!, entities.Object, store, sender, Mock.Of<IBlockCacheAppService>(), config, null!, mongo.Database,
            null!, null!, null!, null!, null!);
        var get = new RequestGetWelcomeMessages { Peer = peer };
        var send = new RequestSendMessage
        {
            Peer = peer, ReceiverId = new TInputUserEmpty(), Welcome = true, Message = "Welcome", RandomId = Random.Shared.NextInt64()
        };
        await Assert.ThrowsAsync<RpcException>(() => service.SendAsync(other, send));
        await Assert.ThrowsAsync<RpcException>(() => service.GetWelcomeAsync(other, get));
        Assert.False(await service.HasWelcomeAsync(chat));
        var sent = Assert.IsType<TRpcResult>(await new SendCommand(service).HandleAsync(input, send));
        var mapping = Assert.IsType<TUpdateMessageID>(Assert.IsType<TUpdates>(sent.Result).Updates[0]);
        Assert.Equal(send.RandomId, mapping.RandomId);
        Assert.True(await service.HasWelcomeAsync(chat));
        var first = Assert.IsType<TWelcomeMessages>(await service.GetWelcomeAsync(input, get));
        Assert.NotEqual(0, first.Hash);
        var original = Assert.IsType<TEphemeralMessage>(Assert.Single(first.Messages));
        Assert.True(original.WelcomeTemplate);
        Assert.Equal(mapping.Id, original.Id);
        get.Hash = first.Hash;
        Assert.IsType<TWelcomeMessagesNotModified>(await service.GetWelcomeAsync(input, get));
        var stale = await new WelcomeMessages(mongo.Database, store).ReadAsync(chat);
        var edit = new RequestEditMessage
        {
            Peer = peer, Id = original.Id, Welcome = true, ReceiverId = new TInputUserEmpty(), Message = "Edited"
        };
        await Assert.ThrowsAsync<RpcException>(() => service.EditAsync(other, edit));
        await service.EditAsync(input, edit);
        await Assert.ThrowsAsync<RpcException>(() => new WelcomeMessages(mongo.Database, store).SaveAsync(chat, stale));
        var edited = Assert.IsType<TWelcomeMessages>(await service.GetWelcomeAsync(input, get));
        Assert.NotEqual(first.Hash, edited.Hash);
        sender.Pushed.Clear();
        await new WelcomeDelivery(mongo.Database, store, sender, config, NullLogger<WelcomeDelivery>.Instance)
            .DeliverAsync(chat, viewer);
        var delivery = Assert.Single(sender.Pushed);
        Assert.Equal(viewer, delivery.Peer.PeerId);
        var update = Assert.IsType<TUpdateNewEphemeralMessage>(Assert.Single(Assert.IsType<TUpdates>(delivery.Data).Updates));
        var received = Assert.IsType<TEphemeralMessage>(update.Message);
        Assert.False(received.WelcomeTemplate);
        Assert.Equal(chat, Assert.IsType<TPeerChannel>(received.FromId).ChannelId);
        Assert.Equal("Edited", received.Message);
        Assert.Equal(viewer, received.ReceiverId);
        Assert.NotEqual(original.Id, received.Id);
        Assert.Equal("Edited", Assert.Single(await service.GetAsync(other, peer, [received.Id])).Message);
        await Assert.ThrowsAsync<RpcException>(() => service.GetAsync(Mock.Of<IRequestInput>(x => x.UserId == 55), peer, [received.Id]));
        foreach (var i in new[] { 2, 3 })
        {
            send.RandomId = Random.Shared.NextInt64();
            send.Message = i.ToString();
            await service.SendAsync(input, send);
        }
        send.RandomId = Random.Shared.NextInt64();
        await Assert.ThrowsAsync<RpcException>(() => service.SendAsync(input, send));
        await Assert.ThrowsAsync<RpcException>(() => service.DeleteWelcomeAsync(other, peer, null));
        await service.DeleteWelcomeAsync(input, peer, original.Id);
        Assert.Equal(2, Assert.IsType<TWelcomeMessages>(await service.GetWelcomeAsync(input, get)).Messages.Count);
        await service.DeleteWelcomeAsync(input, peer, null);
        Assert.Empty(Assert.IsType<TWelcomeMessages>(await service.GetWelcomeAsync(input, get)).Messages);
        Assert.False(await service.HasWelcomeAsync(chat));
    }
}
