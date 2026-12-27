using EventFlow.Queries;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.UserConfig;
using MyTelegram.Messenger.Handlers.LatestLayer.Updates;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Messenger.Tests.TestDoubles;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Reactions;

/// <summary>
/// updateMessageReactions has no pts, so updates.getDifference can deliver it again after a restart.
/// A repeated copy must not present an already read reaction as new.
/// </summary>
public class StoredReactionUpdatesTests
{
    private const long UserId = 3003;
    private const long FriendId = 3004;
    private const int MsgId = 15;
    private const int ReactionDate = 1_700_000_000;
    private static readonly Peer Friend = new(PeerType.User, FriendId);

    [Fact]
    public async Task Replayed_reaction_is_not_unread_once_the_message_was_viewed()
    {
        var updates = new List<IUpdate> { Stored() };
        await StoredReactionUpdates.RefreshAsync(
            Processor(new() { [ReactionReadState.GetMessageKey(Friend, MsgId)] = ReactionDate + 1 }), UserId, updates);

        Single(updates).Unread.ShouldBeFalse();
    }

    [Fact]
    public async Task Reaction_that_was_never_read_stays_unread()
    {
        var updates = new List<IUpdate> { Stored() };
        await StoredReactionUpdates.RefreshAsync(Processor([]), UserId, updates);

        Single(updates).Unread.ShouldBeTrue();
    }

    [Fact]
    public async Task Repeated_updates_collapse_and_other_updates_are_kept()
    {
        var other = new TUpdateConfig();
        var updates = new List<IUpdate> { Stored(), other, Stored() };
        await StoredReactionUpdates.RefreshAsync(Processor([]), UserId, updates);

        updates.Count.ShouldBe(2);
        updates.ShouldContain(other);
    }

    [Fact]
    public async Task Update_for_a_deleted_message_is_dropped()
    {
        var updates = new List<IUpdate> { Stored() };
        await StoredReactionUpdates.RefreshAsync(Processor([], messageExists: false), UserId, updates);

        updates.ShouldBeEmpty();
    }

    [Fact]
    public async Task Viewing_a_message_records_the_read_only_while_it_is_unread()
    {
        var key = ReactionReadState.GetMessageKey(Friend, MsgId);
        var input = SecretChatTestHarness.Input(UserId, permAuthKeyId: 55);

        var bus = new RecordingCommandBus();
        await new ReactionReadService(Processor([]), bus).ReadAsync(input, [Message()]);
        bus.Published.OfType<UpdateUserConfigCommand>().ShouldHaveSingleItem().Key.ShouldBe(key);
        bus.Published.OfType<ReadUnreadReactionsCommand>().ShouldHaveSingleItem();

        var again = new RecordingCommandBus();
        await new ReactionReadService(Processor(new() { [key] = ReactionDate }), again).ReadAsync(input, [Message()]);
        again.Published.ShouldBeEmpty();
    }

    private static TMessagePeerReaction Single(List<IUpdate> updates) =>
        updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateMessageReactions>().Reactions
            .ShouldBeOfType<TMessageReactions>().RecentReactions!.ShouldHaveSingleItem().ShouldBeOfType<TMessagePeerReaction>();

    private static TUpdateMessageReactions Stored() => new()
    {
        Peer = new TPeerUser { UserId = FriendId },
        MsgId = MsgId,
        Reactions = new TMessageReactions
        {
            Results = [],
            RecentReactions =
            [
                new TMessagePeerReaction
                {
                    PeerId = new TPeerUser { UserId = FriendId }, Date = ReactionDate, Unread = true,
                    Reaction = new TReactionEmoji { Emoticon = "❤" }
                }
            ]
        }
    };

    private static IMessageReadModel Message()
    {
        var message = new Mock<IMessageReadModel>();
        message.SetupGet(m => m.MessageId).Returns(MsgId);
        message.SetupGet(m => m.OwnerPeerId).Returns(UserId);
        message.SetupGet(m => m.SenderUserId).Returns(UserId);
        message.SetupGet(m => m.ToPeerType).Returns(PeerType.User);
        message.SetupGet(m => m.ToPeerId).Returns(FriendId);
        message.SetupGet(m => m.RecentReactions2).Returns(
        [
            new MessagePeerReaction
            {
                PeerId = Friend, SenderUserId = FriendId, Date = ReactionDate,
                Reaction = new TReactionEmoji { Emoticon = "❤" }
            }
        ]);
        return message.Object;
    }

    private static IQueryProcessor Processor(Dictionary<string, int> dates, bool messageExists = true)
    {
        var processor = new Mock<IQueryProcessor>();
        processor.Setup(p => p.ProcessAsync(It.IsAny<GetMessagesByIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetMessagesByIdListQuery q, CancellationToken _) =>
                messageExists && q.MessageIdList.Contains(MessageId.Create(UserId, MsgId).Value) ? [Message()] : []);
        processor.Setup(p => p.ProcessAsync(It.IsAny<GetReactionReadDatesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReactionReadDates(dates));
        return processor.Object;
    }
}
