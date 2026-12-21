using System.Linq;
using MyTelegram.Domain.Aggregates.Messaging;
using Shouldly;

namespace MyTelegram.Domain.Tests.UnitTests.Aggregates.Messaging;

/// <summary>
/// Regression tests for the reaction merge in <see cref="MessageAggregate.UpdateMessageReactions"/>.
/// The command now carries only the acting user's own reactions and the aggregate merges them against
/// its authoritative state, so a reaction by one user can never clobber a concurrent reaction by another.
/// </summary>
public class MessageReactionMergeTests : TestsFor<MessageAggregate>
{
    private const long UserA = 111;
    private const long UserB = 222;

    public MessageReactionMergeTests()
    {
        // MessageId has a strict 'message-[guid]' identity syntax that AutoFixture cannot satisfy.
        Fixture.Customize<MessageId>(c => c.FromFactory(() => MessageId.Create(1000, 1)));
    }

    [Fact]
    public void Layer225_moderation_removes_visible_sender_only_and_preserves_stars()
    {
        Sut.CreateOutboxMessage(A<RequestInfo>(), A<MessageItem>());
        var target = new Peer(PeerType.Channel, 800000000001);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [], new Reaction(UserA, null, null, IsPaid: true), 12);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [
            new Reaction(UserA, "a", null) { SendAsChannelId = target.PeerId },
            new Reaction(UserA, null, 123) { SendAsChannelId = target.PeerId }]);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [new Reaction(UserB, "a", null)]);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [], moderatedPeer: new Peer(PeerType.User, UserA));
        LastReactions().Count.ShouldBe(4);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [], moderatedPeer: target, bulk: true);
        LastReactions().Single(r => r.IsPaid).Count.ShouldBe(12);
        LastReactions().Single(r => !r.IsPaid).UserId.ShouldBe(UserB);
        var count = Sut.UncommittedEvents.Count();
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [], moderatedPeer: target, bulk: true);
        Sut.UncommittedEvents.Count().ShouldBe(count);
    }

    [Fact]
    public void Reaction_by_one_user_does_not_clobber_another_users_reaction()
    {
        Sut.CreateOutboxMessage(A<RequestInfo>(), A<MessageItem>());

        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [new Reaction(UserA, "\U0001F44D", null, 1)]);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [new Reaction(UserB, "❤", null, 2)]);

        var reactions = LastReactions();
        reactions.Count(r => r.UserId == UserA).ShouldBe(1);
        reactions.Count(r => r.UserId == UserB).ShouldBe(1);
    }

    [Fact]
    public void Reacting_again_replaces_only_the_callers_own_reaction()
    {
        Sut.CreateOutboxMessage(A<RequestInfo>(), A<MessageItem>());

        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [new Reaction(UserA, "\U0001F44D", null, 1)]);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [new Reaction(UserB, "❤", null, 2)]);

        // User A changes their reaction: B is preserved, A is replaced, not duplicated.
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [new Reaction(UserA, "\U0001F525", null, 3)]);

        var reactions = LastReactions();
        reactions.Count(r => r.UserId == UserA).ShouldBe(1);
        reactions.Single(r => r.UserId == UserA).Emoticon.ShouldBe("\U0001F525");
        reactions.Count(r => r.UserId == UserB).ShouldBe(1);
    }

    [Fact]
    public void Removing_own_reaction_leaves_other_users_untouched()
    {
        Sut.CreateOutboxMessage(A<RequestInfo>(), A<MessageItem>());

        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [new Reaction(UserA, "\U0001F44D", null, 1)]);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [new Reaction(UserB, "❤", null, 2)]);

        // User A clears their reactions (empty list): B must remain.
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, []);

        var reactions = LastReactions();
        reactions.Count(r => r.UserId == UserA).ShouldBe(0);
        reactions.Count(r => r.UserId == UserB).ShouldBe(1);
    }

    [Fact]
    public void Paid_settlement_totals_survive_replay_privacy_and_regular_reactions()
    {
        Sut.CreateOutboxMessage(A<RequestInfo>(), A<MessageItem>());
        var paid = new Reaction(UserA, null, null, IsPaid: true);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [], paid, 2500);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [], paid, 2500);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [], paid with { Anonymous = true }, null);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [new Reaction(UserA, "❤", null)]);
        var donor = LastReactions().Single(r => r.IsPaid);
        donor.Count.ShouldBe(2500);
        donor.Anonymous.ShouldBeTrue();
        Reaction.CompactPaid([paid, paid, paid]).Single().Count.ShouldBe(3);
    }

    [Fact]
    public void Switching_from_channel_to_self_replaces_only_the_owners_reaction()
    {
        Sut.CreateOutboxMessage(A<RequestInfo>(), A<MessageItem>());
        var channel = new Peer(PeerType.Channel, 800000000001);
        var reaction = new Reaction(UserA, "❤", null) { SendAsChannelId = channel.PeerId };
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [reaction]);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserB, [new Reaction(UserB, "❤", null)]);
        LastReactions().Single(r => r.UserId == UserA).GetVisiblePeer().ShouldBe(channel);

        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [new Reaction(UserA, null, 123)]);
        LastReactions().Single(r => r.UserId == UserA).GetVisiblePeer().ShouldBe(new Peer(PeerType.User, UserA));
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, [reaction]);
        Sut.UpdateMessageReactions(A<RequestInfo>(), UserA, []);
        LastReactions().Single().UserId.ShouldBe(UserB);
    }

    [Fact]
    public void Snapshot_restores_channel_attribution_and_owner()
    {
        var state = new MessageState();
        var reaction = new Reaction(UserA, null, 123) { SendAsChannelId = 800000000001 };
        state.LoadSnapshot(new MessageSnapshot(A<MessageItem>(), [], 0, false, 0, false, 0, false,
            recentReactions: [reaction]));
        state.RecentReactions.Single().ShouldBe(reaction);
        state.LoadSnapshot(new MessageSnapshot(A<MessageItem>(), [], 0, false, 0, false, 0, false));
        state.RecentReactions.ShouldBeEmpty();
    }

    private List<Reaction> LastReactions() =>
        Sut.UncommittedEvents.Last().AggregateEvent.ShouldBeOfType<MessageReactionsUpdatedEvent>().Reactions;
}
