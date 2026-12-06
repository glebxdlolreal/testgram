using MyTelegram.Schema;

namespace MyTelegram.Domain.Tests.UnitTests.Aggregates.Channel;

public class ChannelAggregateTests : TestsFor<ChannelAggregate>
{
    public ChannelAggregateTests()
    {
        Fixture.Customize<ChannelId>(x => x.FromFactory(() => ChannelId.Create(MyTelegramConsts.ChannelInitId + 1)));
    }

    [Fact]
    public void EditAbout_For_Not_Exists_Channel_Throws_Exception()
    {
        Assert.Throws<DomainError>(() => Sut.EditChannelAbout(A<RequestInfo>(), 1, "test"));
    }

    [Fact]
    public void EditAbout_Success_Test()
    {
        var about = "test about";
        var aggregateEvent = A<ChannelCreatedEvent>();
        var channelCreatedEvent = ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1);
        Sut.ApplyEvents(new IDomainEvent[] { channelCreatedEvent });
        var requestInfo = A<RequestInfo>() with { UserId = aggregateEvent.CreatorId };

        Sut.EditChannelAbout(requestInfo, aggregateEvent.CreatorId, about);

        var uncommittedEvent = Sut.UncommittedEvents.Single().AggregateEvent.ShouldBeOfType<ChannelAboutEditedEvent>();
        uncommittedEvent.About.ShouldBe(about);
    }

    [Fact]
    public void EditAbout_With_Text_Length_GreaterThan_ChatAbout_Max_Length_Throws_Exception()
    {
        var longAbout = string.Join("", Enumerable.Repeat("a", MyTelegramConsts.ChatAboutMaxLength + 1));
        var aggregateEvent = A<ChannelCreatedEvent>();
        var channelCreatedEvent = ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1);
        Sut.ApplyEvents(new IDomainEvent[] { channelCreatedEvent });
        var requestInfo = A<RequestInfo>() with { UserId = aggregateEvent.CreatorId };

        var exception = Assert.Throws<RpcException>(() => Sut.EditChannelAbout(requestInfo, aggregateEvent.CreatorId, longAbout));

        exception.Message.ShouldBe(RpcErrors.RpcErrors400.ChatAboutTooLong.Message);
    }

    [Fact]
    public void Non_Admin_EditAbout_Throws_Exception()
    {
        var about = "test about";
        var aggregateEvent = A<ChannelCreatedEvent>();
        var channelCreatedEvent = ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1);
        Sut.ApplyEvents(new IDomainEvent[] { channelCreatedEvent });

        var exception = Assert.Throws<RpcException>(() => Sut.EditChannelAbout(A<RequestInfo>(), aggregateEvent.CreatorId + 1, about));

        exception.Message.ShouldBe(RpcErrors.RpcErrors400.ChatAdminRequired.Message);
    }

    [Fact]
    public void Toggle_NoForwards_Emits_Change()
    {
        var aggregateEvent = A<ChannelCreatedEvent>();
        Sut.ApplyEvents([ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1)]);

        Sut.ToggleChannelNoForwards(A<RequestInfo>() with { UserId = aggregateEvent.CreatorId }, true);

        var noForwardsChanged = Sut.UncommittedEvents.Single().AggregateEvent
            .ShouldBeOfType<ChannelNoForwardsChangedEvent>();
        noForwardsChanged.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void Toggle_NoForwards_Creator_Can_Enable_And_Disable()
    {
        var aggregateEvent = A<ChannelCreatedEvent>();
        var created = ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1);
        var enabledEvent = ADomainEvent<ChannelAggregate, ChannelId, ChannelNoForwardsChangedEvent>(
            new ChannelNoForwardsChangedEvent(A<RequestInfo>() with { UserId = aggregateEvent.CreatorId }, aggregateEvent.ChannelId, true),
            2);
        Sut.ApplyEvents([created, enabledEvent]);

        Sut.ToggleChannelNoForwards(A<RequestInfo>() with { UserId = aggregateEvent.CreatorId }, false);

        var disabled = Sut.UncommittedEvents.Single().AggregateEvent
            .ShouldBeOfType<ChannelNoForwardsChangedEvent>();
        disabled.ChannelId.ShouldBe(aggregateEvent.ChannelId);
        disabled.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void Toggle_NoForwards_By_Admin_Even_With_ChangeInfo_Throws_ChatAdminRequired()
    {
        var aggregateEvent = A<ChannelCreatedEvent>();
        var adminUserId = aggregateEvent.CreatorId + 1;
        var adminRights = new ChatAdminRights(
            changeInfo: true,
            postMessages: true,
            editMessages: true,
            deleteMessages: true,
            banUsers: true,
            inviteUsers: true,
            pinMessages: true,
            addAdmins: true,
            anonymous: false,
            manageCall: true,
            other: true,
            manageTopics: true,
            postStories: true,
            editStories: true,
            deleteStories: true,
            manageDirectMessages: true,
            manageRanks: true);
        var created = ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1);
        var adminPromoted = ADomainEvent<ChannelAggregate, ChannelId, ChannelAdminRightsEditedEvent>(
            new ChannelAdminRightsEditedEvent(
                A<RequestInfo>() with { UserId = aggregateEvent.CreatorId },
                aggregateEvent.ChannelId,
                aggregateEvent.CreatorId,
                true,
                adminUserId,
                false,
                true,
                true,
                adminRights,
                string.Empty,
                false,
                100,
                aggregateEvent.Broadcast,
                false),
            2);
        Sut.ApplyEvents([created, adminPromoted]);

        var exception = Assert.Throws<RpcException>(() =>
            Sut.ToggleChannelNoForwards(A<RequestInfo>() with { UserId = adminUserId }, true));

        exception.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatAdminRequired);
    }

    [Fact]
    public void Toggle_NoForwards_By_NonAdmin_Member_Throws_ChatAdminRequired()
    {
        var aggregateEvent = A<ChannelCreatedEvent>();
        Sut.ApplyEvents([ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1)]);
        var nonAdminUserId = aggregateEvent.CreatorId + 99;

        var exception = Assert.Throws<RpcException>(() =>
            Sut.ToggleChannelNoForwards(A<RequestInfo>() with { UserId = nonAdminUserId }, true));

        exception.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatAdminRequired);
    }

    [Fact]
    public void Toggle_NoForwards_With_Unchanged_Value_Throws_Exception()
    {
        var aggregateEvent = A<ChannelCreatedEvent>();
        Sut.ApplyEvents([ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1)]);

        var exception = Assert.Throws<RpcException>(() =>
            Sut.ToggleChannelNoForwards(A<RequestInfo>() with { UserId = aggregateEvent.CreatorId }, false));

        exception.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatNotModified);
    }

    [Fact]
    public void Toggle_NoForwards_True_When_Already_True_Throws_ChatNotModified()
    {
        var aggregateEvent = A<ChannelCreatedEvent>();
        var created = ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1);
        var enabledEvent = ADomainEvent<ChannelAggregate, ChannelId, ChannelNoForwardsChangedEvent>(
            new ChannelNoForwardsChangedEvent(A<RequestInfo>() with { UserId = aggregateEvent.CreatorId }, aggregateEvent.ChannelId, true),
            2);
        Sut.ApplyEvents([created, enabledEvent]);

        var exception = Assert.Throws<RpcException>(() =>
            Sut.ToggleChannelNoForwards(A<RequestInfo>() with { UserId = aggregateEvent.CreatorId }, true));

        exception.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatNotModified);
    }

    [Fact]
    public void CheckChannelState_For_Not_Exists_Channel_Throws_Exception()
    {
        Assert.Throws<DomainError>(() => Sut.CheckChannelState(A<RequestInfo>(),
            1,
            1,
            0,
            MessageSubType.Normal));
    }

    [Fact]
    public void CheckChannelState_For_Broadcast_Channel_With_Non_Creator_Throws_Exception()
    {
        //var aggregateEvent = A<ChannelCreatedEvent>();
        //var domainEvent = ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1);
        //Sut.ApplyEvents(new IDomainEvent[] { domainEvent });
        var creatorId = 1;
        var senderPeerId = 2;
        Sut.CreateChannel(A<RequestInfo>(),
            1,
            creatorId,
            true,
            false,
            "test",
            null,
            null,
            null,
            0,
            1,
            1,
            new TMessageActionChatCreate
            {
                Title = "test",
                Users = []
            },
            0,
            false,
            null,
            null,
            null,
            false,
            false, [], []);

        var exception = Assert.Throws<RpcException>(() =>
            Sut.CheckChannelState(A<RequestInfo>(), senderPeerId,
                1,
                1,
                MessageSubType.Normal));

        exception.RpcError.ShouldBe(RpcErrors.RpcErrors403.ChatWriteForbidden);
    }

    [Fact]
    public void CheckChannelState_For_Banned_SendMessage_Rights_MegaGroup_Throws_Exception()
    {
        var creatorId = 1;
        var senderPeerId = 2;
        var requestInfo = A<RequestInfo>() with { UserId = creatorId };
        Sut.CreateChannel(requestInfo,
            1,
            creatorId,
            false,
            true,
            "test",
            null,
            null,
            null,
            1,
            1,
            1,
            new TMessageActionChatCreate
            {
                Title = "test",
                Users = []
            },
            0, false, null, null, null,
            false, false, [], [], false, false, []);
        var bannedWriteMessageRights = new ChatBannedRights(false,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            true, true, true, true, true, true, true, true, true,
            int.MaxValue);
        Sut.EditChannelDefaultBannedRights(requestInfo, bannedWriteMessageRights, creatorId);

        var exception = Assert.Throws<RpcException>(() =>
            Sut.CheckChannelState(A<RequestInfo>(), senderPeerId,
                1,
                1,
                MessageSubType.Normal));

        exception.RpcError.ShouldBe(RpcErrors.RpcErrors403.ChatWriteForbidden);
    }

    [Fact]
    public void CheckChannelState_For_Enabled_Slow_Mode_Test()
    {
        var creatorId = 1;
        var senderPeerId = 2;
        Sut.CreateChannel(A<RequestInfo>(),
            1,
            creatorId,
            false,
            true,
            "test",
            null,
            null,
            null,
            1,
            1,
            1,
            new TMessageActionChatCreate
            {
                Title = "test",
                Users = []
            },
            0,
            false, null, null, null,
            false, false, [], []);
        Sut.ToggleSlowMode(A<RequestInfo>(), 60, 1);
        var checkStateCompletedEvent = new CheckChannelStateCompletedEvent(
            A<RequestInfo>(),
            senderPeerId,
            1,
            DateTime.UtcNow.ToTimestamp(),
            false,
            0,
            new List<long>(),
            null);
        var domainEvent = ADomainEvent<ChannelAggregate, ChannelId, CheckChannelStateCompletedEvent>(checkStateCompletedEvent, 3);
        Sut.ApplyEvents(new IDomainEvent[] { domainEvent });

        var exception = Assert.Throws<RpcException>(() => Sut.CheckChannelState(A<RequestInfo>(), senderPeerId, 2, DateTime.UtcNow.ToTimestamp(), MessageSubType.Normal));

        exception.RpcError.Message.ShouldStartWith("SLOWMODE_WAIT_");
    }

    [Fact]
    public void CheckChannelState_Test()
    {
        var creatorId = 1;
        var senderPeerId = 2;
        var aggregateEvent = new ChannelCreatedEvent(A<RequestInfo>(),
            1,
            creatorId,
            false,
            true,
            "test",
            null,
            null,
            null,
            1,
            1,
            1,
            new TMessageActionChatCreate
            {
                Title = "test",
                Users = []
            },
            0, false, null, null, null,
            false, false, [], [], false, false, []);
        Sut.ApplyEvents([ADomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateEvent, 1)]);

        Sut.CheckChannelState(A<RequestInfo>(), senderPeerId, 1, DateTime.UtcNow.ToTimestamp(), MessageSubType.Normal);

        Sut.UncommittedEvents.Single().AggregateEvent.ShouldBeOfType<CheckChannelStateCompletedEvent>();
    }
}
