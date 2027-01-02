using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.QueryHandlers.MongoDB.Channel;

public sealed class GetInNewsChannelIdListQueryHandler(IMongoDatabase database)
    : IQueryHandler<GetInNewsChannelIdListQuery, IReadOnlyCollection<long>>
{
    public async Task<IReadOnlyCollection<long>> ExecuteQueryAsync(
        GetInNewsChannelIdListQuery query,
        CancellationToken cancellationToken)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("user_id", query.UserId) &
                     Builders<BsonDocument>.Filter.Eq("in_news", true);
        var documents = await database.GetCollection<BsonDocument>(query.CollectionName)
            .Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("channel_id"))
            .ToListAsync(cancellationToken);

        return documents.Select(document => document["channel_id"].ToInt64()).ToArray();
    }
}
