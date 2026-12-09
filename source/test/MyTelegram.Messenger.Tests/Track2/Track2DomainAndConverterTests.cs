using EventFlow.Aggregates;
using EventFlow.ReadStores;
using Moq;
using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Converters.TLObjects.LatestLayer;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Shared;
using MyTelegram.ReadModel.Impl;
using MyTelegram.Schema;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Track2;

public sealed class Track2DomainAndConverterTests
{
    private const long ChannelIdValue = 800_000_555_001;
    private const long OwnerId = 10_001;
    private const long NewOwnerId = 10_002;
    private const long NonAdminId = 10_003;

    private static RequestInfo Req(long userId = OwnerId) =>
        RequestInfo.Empty with { UserId = userId, ReqMsgId = 1, RequestId = Guid.NewGuid(), Layer = 224 };

    private static ChannelAggregate CreateSupergroup(bool broadcast = false, bool forum = false)
    {
        var agg = new ChannelAggregate(ChannelId.Create(ChannelIdValue));
        agg.CreateChannel(
            Req(OwnerId),
            ChannelIdValue,
            OwnerId,
            broadcast: broadcast,
            megaGroup: !broadcast,
            title: "Track2 Test Group",
            about: "Initial about",
            geoPoint: null,
            address: null,
            accessHash: 123456L,
            date: 1700000000,
            randomId: 999L,
            messageAction: new TMessageActionChannelCreate { Title = "Track2 Test Group" },
            ttlPeriod: null,
            migratedFromChat: false,
            migratedFromChatId: null,
            migratedMaxId: null,
            photoId: null,
            forum: forum);
        return agg;
    }

    private static IDomainEvent<TAggregate, TId, TEvent> WrapEvent<TAggregate, TId, TEvent>(TId id, TEvent ev)
        where TAggregate : IAggregateRoot<TId>
        where TId : global::EventFlow.Core.IIdentity
        where TEvent : IAggregateEvent<TAggregate, TId>
    {
        var mock = new Mock<IDomainEvent<TAggregate, TId, TEvent>>();
        mock.SetupGet(x => x.AggregateIdentity).Returns(id);
        mock.SetupGet(x => x.AggregateEvent).Returns(ev);
        return mock.Object;
    }

    [Fact]
    public void ChannelAggregate_EditChannelCreator_TransfersCreator_AndRejectsNonCreatorOrSelf()
    {
        var agg = CreateSupergroup();

        var exNonCreator = Should.Throw<RpcException>(() => agg.EditChannelCreator(Req(NonAdminId), NewOwnerId, "", 1700000100));
        exNonCreator.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");

        var exSelf = Should.Throw<RpcException>(() => agg.EditChannelCreator(Req(OwnerId), OwnerId, "", 1700000100));
        exSelf.RpcError.Message.ShouldBe("CHAT_NOT_MODIFIED");

        agg.EditChannelCreator(Req(OwnerId), NewOwnerId, "Founder", 1700000100);
        var ev = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelCreatorChangedEvent>().Single();
        ev.ChannelId.ShouldBe(ChannelIdValue);
        ev.OldCreatorUserId.ShouldBe(OwnerId);
        ev.NewCreatorUserId.ShouldBe(NewOwnerId);

        // Old owner can no longer transfer again; new owner can.
        var exOldOwner = Should.Throw<RpcException>(() => agg.EditChannelCreator(Req(OwnerId), NonAdminId, "", 1700000200));
        exOldOwner.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");

        // Apply to ChannelReadModel
        var readModel = new ChannelReadModel();
        readModel.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<ChannelAggregate, ChannelId, ChannelCreatorChangedEvent>(ChannelId.Create(ChannelIdValue), ev), CancellationToken.None);
        readModel.CreatorId.ShouldBe(NewOwnerId);
    }

    [Fact]
    public void ChannelAggregate_SetChannelStickerSet_AppliesToReadModelsAndChannelFullMapper()
    {
        var agg = CreateSupergroup();
        agg.SetChannelStickerSet(Req(OwnerId), 777L, 888L, "Cats Pack", "cats_pack", 25, 12345);

        var ev = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelStickerSetUpdatedEvent>().Single();
        ev.StickerSetId.ShouldBe(777L);
        ev.StickerSetShortName.ShouldBe("cats_pack");

        var fullReadModel = new ChannelFullReadModel();
        fullReadModel.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<ChannelAggregate, ChannelId, ChannelStickerSetUpdatedEvent>(ChannelId.Create(ChannelIdValue), ev), CancellationToken.None);
        fullReadModel.StickerSetId.ShouldBe(777L);
        fullReadModel.StickerSetShortName.ShouldBe("cats_pack");
        fullReadModel.StickerSetTitle.ShouldBe("Cats Pack");
        fullReadModel.StickerSetCount.ShouldBe(25);
        fullReadModel.StickerSetHash.ShouldBe(12345);

        var mapper = new ChannelFullMapper();
        var mapped = mapper.Map(fullReadModel);
        mapped.Stickerset.ShouldNotBeNull();
        mapped.Stickerset!.Id.ShouldBe(777L);
        mapped.Stickerset.ShortName.ShouldBe("cats_pack");
        mapped.Stickerset.Title.ShouldBe("Cats Pack");
        mapped.Stickerset.Count.ShouldBe(25);
        mapped.Stickerset.Hash.ShouldBe(12345);

        // Clearing stickerset
        agg.SetChannelStickerSet(Req(OwnerId), null, null, null, null, 0, 0);
        var clearEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelStickerSetUpdatedEvent>().Last();
        fullReadModel.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<ChannelAggregate, ChannelId, ChannelStickerSetUpdatedEvent>(ChannelId.Create(ChannelIdValue), clearEv), CancellationToken.None);
        mapper.Map(fullReadModel).Stickerset.ShouldBeNull();
    }

    [Fact]
    public void ChannelAggregate_ConvertToGigagroup_ToggleForum_ToggleJoinToSend_SetTtl_UpdateReadModelsAndConverters()
    {
        var agg = CreateSupergroup();

        // ToggleForum enable + tabs
        agg.ToggleForum(Req(OwnerId), true, true);
        var forumEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelForumToggledEvent>().Single();
        forumEv.Enabled.ShouldBeTrue();
        forumEv.ForumTabs.ShouldBeTrue();

        // Cannot convert forum to gigagroup
        var exForum = Should.Throw<RpcException>(() => agg.ConvertToGigagroup(Req(OwnerId)));
        exForum.RpcError.Message.ShouldBe("FORUM_ENABLED");

        // Disable forum, then convert to gigagroup
        agg.ToggleForum(Req(OwnerId), false, false);
        agg.ConvertToGigagroup(Req(OwnerId));
        var gigaEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelConvertedToGigagroupEvent>().Single();
        gigaEv.ChannelId.ShouldBe(ChannelIdValue);

        // Duplicate conversion rejected
        var exDup = Should.Throw<RpcException>(() => agg.ConvertToGigagroup(Req(OwnerId)));
        exDup.RpcError.Message.ShouldBe("CHAT_NOT_MODIFIED");

        // ToggleJoinToSend
        agg.ToggleJoinToSend(Req(OwnerId), true);
        var joinEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelJoinToSendUpdatedEvent>().Single();
        joinEv.Enabled.ShouldBeTrue();

        // SetChannelTtlPeriod
        agg.SetChannelTtlPeriod(Req(OwnerId), 86400);
        var ttlEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ChannelTtlPeriodUpdatedEvent>().Single();
        ttlEv.TtlPeriod.ShouldBe(86400);

        // Apply to ChannelReadModel & verify ChannelConverter maps Gigagroup, ForumTabs, JoinToSend
        var readModel = new ChannelReadModel();
        readModel.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<ChannelAggregate, ChannelId, ChannelForumToggledEvent>(ChannelId.Create(ChannelIdValue), forumEv), CancellationToken.None);
        readModel.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<ChannelAggregate, ChannelId, ChannelConvertedToGigagroupEvent>(ChannelId.Create(ChannelIdValue), gigaEv), CancellationToken.None);
        readModel.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<ChannelAggregate, ChannelId, ChannelJoinToSendUpdatedEvent>(ChannelId.Create(ChannelIdValue), joinEv), CancellationToken.None);
        readModel.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<ChannelAggregate, ChannelId, ChannelTtlPeriodUpdatedEvent>(ChannelId.Create(ChannelIdValue), ttlEv), CancellationToken.None);

        var converted = (TChannel)new ChannelConverter().ToChannel(readModel);
        converted.Forum.ShouldBeTrue();
        converted.ForumTabs.ShouldBeTrue();
        converted.Gigagroup.ShouldBeTrue();
        converted.JoinToSend.ShouldBeTrue();
        readModel.TtlPeriod.ShouldBe(86400);
    }

    [Fact]
    public void DialogAggregate_AndReadModel_TrackViewForumAsMessages_TtlPeriod_AndUnreadMark()
    {
        var peer = new Peer(PeerType.Channel, ChannelIdValue);
        var dialogId = DialogId.Create(OwnerId, peer);
        var agg = new DialogAggregate(dialogId);
        agg.CreateDialog(Req(OwnerId), OwnerId, peer, 0, 1);

        agg.ToggleViewForumAsMessages(Req(OwnerId), OwnerId, peer, true);
        var viewEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<DialogViewForumAsMessagesChangedEvent>().Single();
        viewEv.Enabled.ShouldBeTrue();

        agg.SetDialogTtlPeriod(Req(OwnerId), OwnerId, peer, 3600);
        var ttlEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<DialogTtlPeriodUpdatedEvent>().Single();
        ttlEv.TtlPeriod.ShouldBe(3600);

        agg.MarkDialogAsUnread(true);
        var unreadEv = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<DialogUnreadMarkChangedEvent>().Single();
        unreadEv.UnreadMark.ShouldBeTrue();

        var rm = new DialogReadModel();
        rm.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<DialogAggregate, DialogId, DialogViewForumAsMessagesChangedEvent>(dialogId, viewEv), CancellationToken.None);
        rm.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<DialogAggregate, DialogId, DialogTtlPeriodUpdatedEvent>(dialogId, ttlEv), CancellationToken.None);
        rm.ApplyAsync(Mock.Of<IReadModelContext>(), WrapEvent<DialogAggregate, DialogId, DialogUnreadMarkChangedEvent>(dialogId, unreadEv), CancellationToken.None);

        rm.ViewForumAsMessages.ShouldBeTrue();
        rm.TtlPeriod.ShouldBe(3600);
        rm.UnreadMark.ShouldBeTrue();

        var mapped = new DialogMapper().Map(rm);
        mapped.UnreadMark.ShouldBeTrue();
    }
}
