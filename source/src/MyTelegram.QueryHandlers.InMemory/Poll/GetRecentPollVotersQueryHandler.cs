namespace MyTelegram.QueryHandlers.InMemory.Poll;

public class GetRecentPollVotersQueryHandler(IQueryOnlyReadModelStore<PollAnswerVoterReadModel> store)
    : IQueryHandler<GetRecentPollVotersQuery, IReadOnlyCollection<long>>
{
    public Task<IReadOnlyCollection<long>> ExecuteQueryAsync(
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

        return Task.FromResult<IReadOnlyCollection<long>>(voters.ToList());
    }
}
