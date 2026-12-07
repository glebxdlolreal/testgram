using System.Buffers;
using System.Reflection;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.ReadStores;
using Moq;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Messages;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Messages.LayerN;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Profile;

public class PersonalChannelAndProfileTabsTests
{
    private const long SelfId = 4001;
    private const long ChannelIdValue = 9000001;

    [Fact]
    public async Task UpdatePersonalChannel_rejects_private_channel_and_megagroup()
    {
        var channelAppService = new Mock<IChannelAppService>();

        var privateBroadcast = new Mock<IChannelReadModel>();
        privateBroadcast.SetupGet(c => c.ChannelId).Returns(ChannelIdValue);
        privateBroadcast.SetupGet(c => c.Broadcast).Returns(true);
        privateBroadcast.SetupGet(c => c.CreatorId).Returns(SelfId);
        privateBroadcast.SetupGet(c => c.UserName).Returns((string?)null);
        channelAppService.Setup(c => c.GetAsync((long?)ChannelIdValue)).ReturnsAsync(privateBroadcast.Object);

        var handler = new UpdatePersonalChannelHandler(
            Mock.Of<ICommandBus>(),
            channelAppService.Object,
            Mock.Of<IAccessHashHelper2>());

        var exPrivate = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUpdatePersonalChannel
            {
                Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 }
            }));
        exPrivate.RpcError.Message.ShouldBe("PUBLIC_BROADCAST_EXPECTED");

        var publicMegagroup = new Mock<IChannelReadModel>();
        publicMegagroup.SetupGet(c => c.ChannelId).Returns(ChannelIdValue);
        publicMegagroup.SetupGet(c => c.Broadcast).Returns(false);
        publicMegagroup.SetupGet(c => c.CreatorId).Returns(SelfId);
        publicMegagroup.SetupGet(c => c.UserName).Returns("mygroup");
        channelAppService.Setup(c => c.GetAsync((long?)ChannelIdValue)).ReturnsAsync(publicMegagroup.Object);

        var exMegagroup = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUpdatePersonalChannel
            {
                Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 }
            }));
        exMegagroup.RpcError.Message.ShouldBe("PUBLIC_BROADCAST_EXPECTED");
    }

    [Fact]
    public async Task GetPersonalChannelHistory_roundtrips_TL_and_rejects_non_bot_caller()
    {
        var req = new RequestGetPersonalChannelHistory
        {
            UserId = new TInputUser { UserId = 4002, AccessHash = 999 },
            Limit = 20,
            MaxId = 10,
            MinId = 2,
            Hash = 123456
        };
        req.ConstructorId.ShouldBe(0x55fb0996u);

        var writer = new ArrayBufferWriter<byte>();
        req.Serialize(writer);
        var buffer = writer.WrittenMemory;
        var ctor = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer.Span);
        buffer = buffer[4..];
        ctor.ShouldBe(0x55fb0996u);
        var decoded = new RequestGetPersonalChannelHistory();
        decoded.Deserialize(ref buffer);
        decoded.Limit.ShouldBe(20);
        decoded.MaxId.ShouldBe(10);
        decoded.MinId.ShouldBe(2);
        decoded.Hash.ShouldBe(123456);

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.IsBotUser(SelfId)).Returns(false);

        var handler = new GetPersonalChannelHistoryHandler(
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IMessageAppService>(),
            Mock.Of<IGetHistoryConverterService>());

        var ex = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, SelfId, req));
        ex.RpcError.Message.ShouldBe("USER_BOT_REQUIRED");
    }

    [Fact]
    public void ProfileTabHelper_validates_tabs_for_broadcast_and_megagroup()
    {
        ProfileTabHelper.ToTabName(new TProfileTabPosts()).ShouldBe("Posts");
        ProfileTabHelper.ToTabName(new TProfileTabGifts()).ShouldBe("Gifts");
        ProfileTabHelper.ToTabName(new TProfileTabMusic()).ShouldBe("Music");
        ProfileTabHelper.ToTabName(null).ShouldBeNull();

        ProfileTabHelper.IsAllowedForChannel("Gifts", broadcast: true).ShouldBeTrue();
        ProfileTabHelper.IsAllowedForChannel("Gifts", broadcast: false).ShouldBeFalse();
        ProfileTabHelper.IsAllowedForChannel("Media", broadcast: false).ShouldBeTrue();
    }

    [Fact]
    public async Task Account_and_Channels_SetMainProfileTab_validate_and_publish_commands()
    {
        MyTelegram.Domain.Aggregates.User.SetMainProfileTabCommand? userCmd = null;
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<MyTelegram.Domain.Aggregates.User.SetMainProfileTabCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<UserAggregate, UserId, IExecutionResult>, CancellationToken>((c, _) => userCmd = (MyTelegram.Domain.Aggregates.User.SetMainProfileTabCommand)c)
            .ReturnsAsync(ExecutionResult.Success());

        var accountHandler = new MyTelegram.Messenger.Handlers.LatestLayer.Account.SetMainProfileTabHandler(commandBus.Object);
        await InvokeAsync(accountHandler, SelfId, new MyTelegram.Schema.Account.RequestSetMainProfileTab { Tab = new TProfileTabGifts() });
        userCmd.ShouldNotBeNull();
        userCmd!.MainProfileTab.ShouldBe("Gifts");

        var nullTabEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(accountHandler, SelfId, new MyTelegram.Schema.Account.RequestSetMainProfileTab { Tab = null! }));
        nullTabEx.RpcError.Message.ShouldBe("INPUT_CONSTRUCTOR_INVALID");

        // Channel handler rejects Gifts on megagroup
        var megagroup = new Mock<IChannelReadModel>();
        megagroup.SetupGet(c => c.ChannelId).Returns(ChannelIdValue);
        megagroup.SetupGet(c => c.Broadcast).Returns(false);
        var channelAppService = new Mock<IChannelAppService>();
        channelAppService.Setup(c => c.GetAsync(ChannelIdValue)).ReturnsAsync(megagroup.Object);

        var channelHandler = new MyTelegram.Messenger.Handlers.LatestLayer.Channels.SetMainProfileTabHandler(
            commandBus.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            channelAppService.Object,
            Mock.Of<IChannelAdminRightsChecker>());

        var giftsEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(channelHandler, SelfId, new MyTelegram.Schema.Channels.RequestSetMainProfileTab
            {
                Channel = new TInputChannel { ChannelId = ChannelIdValue, AccessHash = 1 },
                Tab = new TProfileTabGifts()
            }));
        giftsEx.RpcError.Message.ShouldBe("BROADCAST_REQUIRED");
    }

    [Fact]
    public async Task ChannelAggregate_SetMainProfileTab_updates_both_read_models_and_throws_CHAT_NOT_MODIFIED()
    {
        var cid = ChannelId.Create(ChannelIdValue);
        var agg = new ChannelAggregate(cid);
        agg.CreateChannel(RequestInfo.Empty, ChannelIdValue, SelfId, true, false, "News", null, null, null, 123,
            1_700_000_000, 1, new TMessageActionChannelCreate { Title = "News" }, null, false, null, null, null, false, false);

        agg.SetMainProfileTab(RequestInfo.Empty with { UserId = SelfId }, "Media");

        var exSame = Should.Throw<RpcException>(() =>
            agg.SetMainProfileTab(RequestInfo.Empty with { UserId = SelfId }, "Media"));
        exSame.RpcError.Message.ShouldBe("CHAT_NOT_MODIFIED");

        var ev = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelMainProfileTabUpdatedEvent>().Single();
        var ctx = Mock.Of<IReadModelContext>();
        var meta = new Metadata();
        var domainEvent = new DomainEvent<ChannelAggregate, ChannelId, ChannelMainProfileTabUpdatedEvent>(
            ev, meta, DateTimeOffset.UtcNow, cid, 2);

        var channelRm = new ChannelReadModel();
        var channelFullRm = new ChannelFullReadModel();
        await channelRm.ApplyAsync(ctx, domainEvent, CancellationToken.None);
        await channelFullRm.ApplyAsync(ctx, domainEvent, CancellationToken.None);

        channelRm.MainProfileTab.ShouldBe("Media");
        channelFullRm.MainProfileTab.ShouldBe("Media");
    }

    private static async Task<object?> InvokeAsync(object handler, long userId, object request)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(handler, [input.Object, request])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
}
