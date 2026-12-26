namespace MyTelegram.QueryHandlers.MongoDB.UserConfig;

public class GetReactionReadDatesQueryHandler(IQueryOnlyReadModelStore<UserConfigReadModel> store)
    : IQueryHandler<GetReactionReadDatesQuery, ReactionReadDates>
{
    public async Task<ReactionReadDates> ExecuteQueryAsync(GetReactionReadDatesQuery query, CancellationToken cancellationToken)
    {
        if (query.Keys.Count == 0)
        {
            return ReactionReadDates.Empty;
        }

        Expression<Func<UserConfigReadModel, bool>> filter = query.TopicPrefix is { } prefix
            ? row => row.UserId == query.UserId && (query.Keys.Contains(row.Key) || row.Key.StartsWith(prefix))
            : row => row.UserId == query.UserId && query.Keys.Contains(row.Key);
        var rows = await store.FindAsync(filter, cancellationToken: cancellationToken);
        return new ReactionReadDates(rows.ToDictionary(row => row.Key, row => ReactionReadState.ParseReadDate(row.Value)));
    }
}
