using System.Text;

namespace MyTelegram.Converters;

/// <summary>
/// Builds <c>pollResults</c> from a poll read model. Shared by the poll and poll-results
/// converters, which otherwise carried identical copies of this logic.
/// </summary>
public static class PollResultsBuilder
{
    private static IPeer VoterPeer(long id) => id >= MyTelegramConsts.ChannelInitId
        ? new TPeerChannel { ChannelId = id }
        : new TPeerUser { UserId = id };

    public static bool CanViewStats(IPollReadModel poll, long userId) =>
        userId > 0 && poll.CreatorUserId == userId && poll.VoteTimeline is { Count: >= 2 } points &&
        points.Any(point => point.Voters > 0);

    /// <summary>
    /// Fills in the per-answer tallies, chosen flags and recent voters.
    /// </summary>
    /// <param name="pollResults">Destination, already mapped from the read model.</param>
    /// <param name="pollReadModel">Poll being rendered.</param>
    /// <param name="chosenOptions">Options the requesting peer picked, for the chosen flag.</param>
    /// <param name="recentVoterPeerIds">Most recent voters, newest first; only used for public polls.</param>
    /// <param name="selfUserId">Requesting user, used to decide whether hidden results may be revealed.</param>
    public static TPollResults Build(
        TPollResults pollResults,
        IPollReadModel pollReadModel,
        IList<string>? chosenOptions,
        IReadOnlyCollection<long>? recentVoterPeerIds = null,
        long selfUserId = 0)
    {
        chosenOptions ??= [];

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var closed = pollReadModel.Closed || (pollReadModel.CloseDate > 0 && pollReadModel.CloseDate <= now);
        var isCreator = selfUserId != 0 && pollReadModel.CreatorUserId == selfUserId;
        pollResults.CanViewStats = CanViewStats(pollReadModel, selfUserId);
        var voted = chosenOptions.Count > 0;

        // hide_results_until_close keeps the tallies secret while voting is open. The
        // creator always sees them, and everyone sees them once the poll is closed.
        var hideResults = pollReadModel.HideResultsUntilClose
                          && !closed
                          && !isCreator;

        // The correct answers and the explanation of a quiz are only revealed after voting,
        // once the poll is closed, or to the poll's creator.
        var revealQuizAnswers = pollReadModel.Quiz && (voted || closed || isCreator);

        if (pollReadModel.AnswerVoters != null)
        {
            var voters = pollReadModel.AnswerVoters.Select(p =>
            {
                var voter = new TPollAnswerVoters
                {
                    Correct = revealQuizAnswers && (p.Correct || (pollReadModel.CorrectAnswers?.Contains(p.Option) ?? false)),
                    Option = Encoding.UTF8.GetBytes(p.Option),
                    Chosen = chosenOptions.Contains(p.Option)
                };
                if (!hideResults)
                {
                    voter.Voters = p.Voters;
                    voter.RecentVoters = pollReadModel.PublicVoters && p.RecentVoterIds != null
                        ? new TVector<IPeer>(p.RecentVoterIds.Select(VoterPeer))
                        : [];
                }
                else
                {
                    voter.Voters = null;
                    voter.RecentVoters = null;
                }

                return voter;
            });
            pollResults.Results = new TVector<IPollAnswerVoters>(voters);
        }
        else
        {
            var voters = pollReadModel.Answers.Select(p =>
            {
                var voter = new TPollAnswerVoters
                {
                    Correct = revealQuizAnswers && (pollReadModel.CorrectAnswers?.Contains(p.Option) ?? false),
                    Option = Encoding.UTF8.GetBytes(p.Option),
                    Chosen = chosenOptions.Contains(p.Option)
                };
                if (!hideResults)
                {
                    voter.Voters = 0;
                    voter.RecentVoters = new TVector<IPeer>();
                }
                else
                {
                    voter.Voters = null;
                    voter.RecentVoters = null;
                }

                return voter;
            });
            pollResults.Results = new TVector<IPollAnswerVoters>(voters);
        }

        if (hideResults)
        {
            pollResults.TotalVoters = 0;
        }

        // Recent voters are only meaningful for non-anonymous polls: exposing them for an
        // anonymous poll would deanonymize the voters.
        pollResults.RecentVoters = null;
        if (pollReadModel.PublicVoters && !hideResults && recentVoterPeerIds is { Count: > 0 })
        {
            pollResults.RecentVoters = new TVector<IPeer>(
                recentVoterPeerIds
                    .Take(MyTelegramConsts.MaxPollRecentVoters)
                    .Select(VoterPeer));
        }

        pollResults.SolutionMedia = revealQuizAnswers
            ? pollReadModel.SolutionMedia.ToTObject<IMessageMedia>()
            : null;
        if (!revealQuizAnswers || string.IsNullOrEmpty(pollReadModel.Solution))
        {
            pollResults.Solution = null;
            pollResults.SolutionEntities = null;
        }
        else
        {
            pollResults.SolutionEntities ??= [];
        }

        return pollResults;
    }
}
