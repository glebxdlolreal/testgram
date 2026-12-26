using MongoDB.Driver.Linq;

namespace MyTelegram.QueryHandlers.MongoDB.Poll;

public class GetRecentPollVotersQueryHandler(IQueryOnlyReadModelStore<PollAnswerVoterReadModel> store)
    : IQueryHandler<GetRecentPollVotersQuery, IReadOnlyCollection<long>>
{
    public async Task<IReadOnlyCollection<long>> ExecuteQueryAsync(
        GetRecentPollVotersQuery query,
        CancellationToken cancellationToken)
    {
        var voters = store.GetAll().Where(p => p.PollId == query.PollId)
            .GroupBy(p => p.VoterPeerId)
            .Select(g => new { VoterPeerId = g.Key, Date = g.Max(p => p.Date) })
            .OrderByDescending(p => p.Date)
            .ThenBy(p => p.VoterPeerId)
            .Take(query.Limit)
            .Select(p => p.VoterPeerId);

        return await voters.ToListAsync(cancellationToken);
    }
}
