using MyTelegram.Domain.Aggregates.Dialog;

namespace MyTelegram.Domain.Tests.UnitTests;

public class PollVoteReadStateTests
{
    [Fact]
    public void TopicReadKeepsOtherTopicsAndLaterVotes()
    {
        var state = new DialogState();
        var peer = new Peer(PeerType.Channel, 41);
        state.Apply(new PollVoteCreatedEvent(1, peer, 7, 1, 3));
        state.Apply(new PollVoteCreatedEvent(1, peer, 9, 2, 5));
        state.Apply(new PollVotesReadEvent(1, peer, 3, 1));
        state.UnreadPolls.Single().MessageId.ShouldBe(9);
        state.Apply(new PollVoteCreatedEvent(1, peer, 7, 2, 3));
        state.UnreadPollVotesCount.ShouldBe(2);
        state.Apply(new PollVotesReadEvent(1, peer, null, 0));
        state.UnreadPolls.ShouldBeEmpty();
    }

    [Fact]
    public void PagesDistinctUnreadPollsInTheRequestedTopic()
    {
        UnreadPoll[] polls = [new(3, 1), new(9, 2), new(5, 1), new(7, 1), new(5, 1)];
        PollVoteReadState.Page(polls, 1, 0, 0, 0, 0, 2).ShouldBe(new[] { 7, 5 });
        PollVoteReadState.Page(polls, 1, 5, -1, 0, 0, 2).ShouldBe(new[] { 5, 3 });
        PollVoteReadState.Page(polls, null, 0, 0, 9, 3, 5).ShouldBe(new[] { 7, 5 });
    }

    [Fact]
    public void ShouldCreateDistinctKeysForPeerScopes()
    {
        var peer = new Peer(PeerType.Channel, 100);

        PollVoteReadState.GetKey(peer).ShouldBe("read_poll_votes:5:100");
        PollVoteReadState.GetKey(peer, 300).ShouldBe("read_poll_votes:5:100:topic:300");
    }

    [Fact]
    public void ShouldNotCollideWithReactionReadState()
    {
        var peer = new Peer(PeerType.Channel, 100);

        PollVoteReadState.GetKey(peer).ShouldNotBe(ReactionReadState.GetKey(peer));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("bad", 0)]
    [InlineData("123", 123)]
    public void ShouldParseReadDate(string? value, int expected)
    {
        PollVoteReadState.ParseReadDate(value).ShouldBe(expected);
    }
}
