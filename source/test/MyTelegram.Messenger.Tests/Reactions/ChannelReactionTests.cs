using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Queries;
using Moq;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.UserConfig;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Reactions;

public class ChannelReactionTests
{
    private const long Owner = 2000001;
    private const long Group = 800000000001;
    private const long Channel = 800000000002;

    [Fact]
    public void Send_as_selection_is_scoped_to_account_and_destination()
    {
        var key = UserConfigId.SendAsKey(Group);
        var id = UserConfigId.Create(Owner, key);
        id.ShouldNotBe(UserConfigId.Create(Owner + 1, key));
        id.ShouldNotBe(UserConfigId.Create(Owner, UserConfigId.SendAsKey(Channel)));
    }

    [Theory]
    [InlineData(Owner)]
    [InlineData(Owner + 1)]
    public async Task List_projects_only_the_channel_and_marks_my_for_the_owner(long viewer)
    {
        var input = Mock.Of<IRequestInput>(x => x.UserId == viewer && x.Layer == 237);
        var reaction = new Reaction(Owner, "❤", null, 123, true) { SendAsChannelId = Channel };
        var changed = new MessageReactionsUpdatedEvent(null!, null!, [reaction], [], null, false);
        var evt = Mock.Of<IDomainEvent<MessageAggregate, MessageId, MessageReactionsUpdatedEvent>>(
            e => e.AggregateEvent == changed);
        var message = new MessageReadModel();
        await message.ApplyAsync(null!, evt, default);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(It.Is<GetReactionReadDatesQuery>(query => query.UserId == viewer),
            It.IsAny<CancellationToken>())).ReturnsAsync(ReactionReadDates.Empty);
        queries.Setup(q => q.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(Group, 1),
            It.IsAny<CancellationToken>())).ReturnsAsync(message);
        var channels = new Mock<IChannelAppService>();
        var group = Mock.Of<IChannelReadModel>();
        channels.Setup(c => c.GetAsync(It.IsAny<long?>())).ReturnsAsync(group);

        var chats = new Mock<IChatConverterService>();
        chats.Setup(c => c.GetChannelListAsync(input, It.Is<List<long>>(ids => ids.Single() == Channel), null))
            .ReturnsAsync([new TChannelForbidden { Id = Channel, Title = "Channel" }]);
        var users = new Mock<IUserConverterService>(MockBehavior.Strict);
        var handler = new GetMessageReactionsListHandler(queries.Object, new PeerHelper(),
            chats.Object, users.Object, channels.Object);

        var result = await handler.HandleAsync(input, new RequestGetMessageReactionsList
        {
            Peer = new TInputPeerChannel { ChannelId = Group }, Id = 1, Limit = 10
        });
        var list = (result is TRpcResult rpc ? rpc.Result : result).ShouldBeOfType<TMessageReactionsList>();
        var item = list.Reactions.Single().ShouldBeOfType<TMessagePeerReaction>();
        item.PeerId.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(Channel);
        item.My.ShouldBe(viewer == Owner);
        item.Big.ShouldBeTrue();
        list.Users.ShouldBeEmpty();
        list.Chats.Single().ShouldBeOfType<TChannelForbidden>().Id.ShouldBe(Channel);

        queries.Setup(q => q.ProcessAsync(It.Is<GetMessagesByIdListQuery>(query =>
                query.MessageIdList.Single() == MessageId.Create(Group, message.MessageId).Value),
            It.IsAny<CancellationToken>())).ReturnsAsync([message]);
        var refresh = new GetMessagesReactionsHandler(queries.Object, new PeerHelper(),
            chats.Object, users.Object, channels.Object);
        var response = await refresh.HandleAsync(input, new RequestGetMessagesReactions
        {
            Peer = new TInputPeerChannel { ChannelId = Group }, Id = [message.MessageId]
        });
        var updates = response.ShouldBeOfType<TRpcResult>().Result.ShouldBeOfType<TUpdates>();
        var reactions = updates.Updates.Single().ShouldBeOfType<TUpdateMessageReactions>().Reactions;
        reactions.Results.Single().ShouldBeOfType<TReactionCount>().ChosenOrder.ShouldBe(viewer == Owner ? 0 : (int?)null);
        var recent = reactions.RecentReactions!.Single().ShouldBeOfType<TMessagePeerReaction>();
        recent.PeerId.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(Channel);
        recent.My.ShouldBe(viewer == Owner);
        updates.Users.ShouldBeEmpty();
        updates.Chats.Count.ShouldBe(1);
    }
}
