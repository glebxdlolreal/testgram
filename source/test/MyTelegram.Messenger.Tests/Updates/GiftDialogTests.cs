using EventFlow.Aggregates;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Sagas;
using MyTelegram.Domain.Sagas.Events;
using MyTelegram.Domain.Sagas.Identities;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Channels;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.QueryServer.DomainEventHandlers;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Updates;

public class GiftDialogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstGiftPushIncludesBothPrivateChatUsers(bool stars)
    {
        var sender = new Peer(PeerType.User, 101);
        var recipient = new Peer(PeerType.User, 202);
        var request = RequestInfo.Empty with { UserId = sender.PeerId, PermAuthKeyId = 123, ReqMsgId = 0 };
        IMessageAction action = stars
            ? new TMessageActionGiftStars { Currency = "USD", Amount = 100, Stars = 50 }
            : new TMessageActionStarGift { Gift = new TStarGift { Id = 1, Sticker = new TDocumentEmpty { Id = 2 }, Stars = 50, ConvertStars = 40 } };
        var item = new MessageItem(sender, recipient, sender, sender.PeerId, 7, string.Empty, 1700000000, 0, true,
            SendMessageType.MessageService, MessageSubType: stars ? MessageSubType.Normal : MessageSubType.StarGift,
            MessageAction: action, Pts: 11);
        var messages = new Mock<IMessageConverterService>();
        messages.Setup(m => m.ToMessage(sender.PeerId, item, null, false)).Returns(new TMessageService
        {
            Out = true, Id = item.MessageId, Date = item.Date, Action = action,
            PeerId = new TPeerUser { UserId = recipient.PeerId }, FromId = new TPeerUser { UserId = sender.PeerId }
        });
        var users = new Mock<IUserConverterService>();
        users.Setup(u => u.GetUserListAsync(request, It.IsAny<List<long>>(), true, false))
            .ReturnsAsync((IRequestWithAccessHashKeyId _, List<long> ids, bool _, bool _) =>
                ids.Select(id => new TUser { Id = id }).ToList());
        var pushes = new Mock<IObjectMessageSender>();
        TUpdates? pushed = null;
        pushes.Setup(s => s.PushMessageToPeerAsync(sender, It.IsAny<IUpdates>(), null, null, null, null,
                item.Pts, It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, IUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>(
                (_, updates, _, _, _, _, _, _, _, _, _) => pushed = updates.ShouldBeOfType<TUpdates>())
            .Returns(Task.CompletedTask);
        var handler = new MessageDomainEventHandler(pushes.Object, UpdateTestBus.Create(), Mock.Of<IIdGenerator>(),
            Mock.Of<IAckCacheService>(), Mock.Of<IChatEventCacheHelper>(), NullLogger<MessageDomainEventHandler>.Instance,
            Mock.Of<IQueryProcessor>(), Mock.Of<IUpdatesConverterService>(), messages.Object, Mock.Of<IBusinessBotNotifier>(),
            users.Object, Mock.Of<IChatConverterService>(), Mock.Of<IChannelAppService>(),
            new SendMessageConverterService(messages.Object, Mock.Of<IObjectMapper>(), NullLogger<SendMessageConverterService>.Instance),
            Mock.Of<IEditMessageConverterService>(), Mock.Of<IInviteToChannelConverterService>(), Mock.Of<IJoinChannelConverterService>(),
            Mock.Of<IPhotoAppService>(), new MessagePushDataBuilder(Mock.Of<IUserAppService>()), Mock.Of<IMongoDatabase>(),
            Mock.Of<IBotGroupPrivacyFilter>(), Mock.Of<IGuestChatDispatcher>());

        await handler.HandleAsync(new DomainEvent<SendMessageSaga, SendMessageSagaId, SendOutboxMessageCompletedSagaEvent>(
            new SendOutboxMessageCompletedSagaEvent(request, [item], null, false, false, null), new Metadata(),
            DateTimeOffset.UtcNow, new SendMessageSagaId($"sendmessagesaga-{Guid.NewGuid()}"), 1), CancellationToken.None);

        pushed.ShouldNotBeNull();
        pushed.Users.Select(u => u.Id).Order().ShouldBe([sender.PeerId, recipient.PeerId]);
        pushed.Updates.OfType<TUpdateNewMessage>().ShouldHaveSingleItem().Message.Id.ShouldBe(item.MessageId);
        users.Verify(u => u.GetUserListAsync(request, It.IsAny<List<long>>(), true, false), Times.Once);
    }
}
