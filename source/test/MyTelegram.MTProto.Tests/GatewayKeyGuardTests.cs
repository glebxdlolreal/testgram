using System.Buffers.Binary;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.GatewayServer.BackgroundServices;
using MyTelegram.GatewayServer.EventHandlers;
using MyTelegram.GatewayServer.Services;

namespace MyTelegram.MTProto.Tests;

public class GatewayKeyGuardTests
{
    [Fact]
    public void Logout_invalidates_every_prior_alias_even_after_relogin_and_replay()
    {
        var history = new KeyHistory();
        history.Observe(1, 11, 3, true);
        history.Observe(1, 13, 4, false);
        history.Observe(1, 12, 2, false);
        history.Observe(1, 12, 5, false);
        history.Observe(1, 11, 1, false);
        history.Observe(1, 0, 3, true);
        history.Observe(2, -21, 1, false);

        history.Denied([]).SetEquals([11, 12]).ShouldBeTrue();
        history.Denied([1]).SetEquals([1, 11, 12, 13]).ShouldBeTrue();
        history.Denied([2]).SetEquals([2, -21, 11, 12]).ShouldBeTrue();
        history.Observe(2, 13, 2, false);
        history.Denied([]).ShouldContain(13);
    }

    [Fact]
    public async Task Refused_request_never_reaches_bus_and_push_buffer_is_released()
    {
        var guard = new Mock<IGatewayKeyGuard>();
        guard.Setup(x => x.Check(-71)).Returns(new ReadOnlyMemory<byte>(BitConverter.GetBytes(-404)));
        var bus = new Mock<IEventBus>(MockBehavior.Strict);
        var sender = new Mock<IClientDataSender>();
        var replies = new List<EncryptedMessageResponse>();
        sender.Setup(x => x.SendAsync(It.IsAny<EncryptedMessageResponse>()))
            .Callback<EncryptedMessageResponse>(replies.Add).Returns(Task.CompletedTask);
        var processor = new MessageDataProcessor(bus.Object, sender.Object, guard.Object);
        var owner = new Mock<IMemoryOwner<byte>>();
        await processor.ProcessAsync(new EncryptedMessage(-71, default, default, "test",
            ConnectionType.Generic, 2, "localhost", Guid.Empty, 0) { MemoryOwner = owner.Object });
        var push = new EncryptedMessageResponseEventHandler(sender.Object, guard.Object);
        await push.HandleEventAsync(new EncryptedMessageResponse(-71, new byte[64], "test", 1)
            { MemoryOwner = owner.Object });
        var packet = new byte[88];
        BinaryPrimitives.WriteInt64LittleEndian(packet, -71);
        await push.HandleEventAsync(new EncryptedMessageResponse(42, packet, "test", 2)
            { MemoryOwner = owner.Object });
        var reply = replies.Single();
        BinaryPrimitives.ReadInt32LittleEndian(reply.Data.Span).ShouldBe(-404);
        owner.Verify(x => x.Dispose(), Times.Exactly(3));
    }
}
