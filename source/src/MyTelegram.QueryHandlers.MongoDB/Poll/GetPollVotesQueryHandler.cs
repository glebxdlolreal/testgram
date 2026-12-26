using MongoDB.Driver.Linq;

namespace MyTelegram.QueryHandlers.MongoDB.Poll;

public class
    GetPollVotesQueryHandler(IQueryOnlyReadModelStore<PollAnswerVoterReadModel> store) : IQueryHandler<GetPollVotesQuery,
    IReadOnlyCollection<IPollAnswerVoterReadModel>>
{
    public async Task<IReadOnlyCollection<IPollAnswerVoterReadModel>> ExecuteQueryAsync(GetPollVotesQuery query,
        CancellationToken cancellationToken)
    {
        Expression<Func<PollAnswerVoterReadModel, bool>> predicate = p => p.PollId == query.PollId;
        predicate = predicate.WhereIf(!string.IsNullOrEmpty(query.Option), p => p.Option == query.Option);

        var voters = await store.GetAll().Where(predicate)
            .GroupBy(p => p.VoterPeerId)
            .Select(g => new { VoterPeerId = g.Key, Date = g.Max(p => p.Date), Votes = g.ToArray() })
            .OrderByDescending(p => p.Date)
            .ThenBy(p => p.VoterPeerId)
            .Skip(query.Skip)
            .Take(query.Limit)
            .ToListAsync(cancellationToken);

        return voters.SelectMany(p => p.Votes.OrderBy(v => v.Option, StringComparer.Ordinal)).ToList();
    }
}
