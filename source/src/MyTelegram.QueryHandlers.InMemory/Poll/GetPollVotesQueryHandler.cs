namespace MyTelegram.QueryHandlers.InMemory.Poll;

public class GetPollVotesQueryHandler(IQueryOnlyReadModelStore<PollAnswerVoterReadModel> store)
    : IQueryHandler<GetPollVotesQuery, IReadOnlyCollection<IPollAnswerVoterReadModel>>
{
    public Task<IReadOnlyCollection<IPollAnswerVoterReadModel>> ExecuteQueryAsync(GetPollVotesQuery query,
        CancellationToken cancellationToken)
    {
        Expression<Func<PollAnswerVoterReadModel, bool>> predicate = p => p.PollId == query.PollId;
        predicate = predicate.WhereIf(!string.IsNullOrEmpty(query.Option), p => p.Option == query.Option);

        var voters = store.GetAll().Where(predicate)
            .GroupBy(p => p.VoterPeerId)
            .Select(g => new { VoterPeerId = g.Key, Date = g.Max(p => p.Date), Votes = g.ToArray() })
            .OrderByDescending(p => p.Date)
            .ThenBy(p => p.VoterPeerId)
            .Skip(query.Skip)
            .Take(query.Limit)
            .ToList();

        return Task.FromResult<IReadOnlyCollection<IPollAnswerVoterReadModel>>(voters.SelectMany(p => p.Votes.OrderBy(v => v.Option, StringComparer.Ordinal)).ToList());
    }
}
