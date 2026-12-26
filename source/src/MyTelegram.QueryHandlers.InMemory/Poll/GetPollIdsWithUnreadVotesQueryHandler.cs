namespace MyTelegram.QueryHandlers.InMemory.Poll;

public class GetPollIdsWithUnreadVotesQueryHandler(IQueryOnlyReadModelStore<PollAnswerVoterReadModel> store)
    : IQueryHandler<GetPollIdsWithUnreadVotesQuery, IReadOnlyCollection<long>>
{
    public Task<IReadOnlyCollection<long>> ExecuteQueryAsync(
        GetPollIdsWithUnreadVotesQuery query,
        CancellationToken cancellationToken)
    {
        var polls = store.GetAll().Where(p => query.PollIds.Contains(p.PollId) &&
                p.Date > query.MinDate && p.VoterPeerId != query.OwnerId)
            .Select(p => p.PollId).Distinct();
        return Task.FromResult<IReadOnlyCollection<long>>(polls.ToList());
    }
}
