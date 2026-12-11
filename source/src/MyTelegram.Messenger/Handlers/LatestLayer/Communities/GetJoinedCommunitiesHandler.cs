using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Communities;

/// <summary>Lists the communities of the caller's linked chats. See https://core.telegram.org/method/communities.getJoinedCommunities</summary>
internal sealed class GetJoinedCommunitiesHandler(IMongoDatabase database, IAccessHashHelper2 hashes)
    : RpcResultObjectHandler<Schema.Communities.RequestGetJoinedCommunities, IChats>
{
    protected override async Task<IChats> HandleCoreAsync(IRequestInput input, Schema.Communities.RequestGetJoinedCommunities obj)
    {
        var f = Builders<BsonDocument>.Filter;
        var members = await database.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel")
            .Find(f.Eq("UserId", input.UserId) & f.Ne("Left", true) & f.Ne("Kicked", true))
            .Project(Builders<BsonDocument>.Projection.Include("ChannelId")).ToListAsync();
        var joined = members.Select(m => m["ChannelId"].ToInt64());
        var rows = await database.GetCollection<BsonDocument>("communities")
            .Find(f.In("_id", joined) | f.Eq("CreatorId", input.UserId)).SortByDescending(r => r["CommunityId"]).ToListAsync();
        return new TChats { Chats = [.. rows.Select(r => ToChat(r, input, hashes))] };
    }

    internal static TCommunity ToChat(BsonDocument row, IRequestInput input, IAccessHashHelper2 hashes)
    {
        var id = row["CommunityId"].ToInt64();
        return new TCommunity
        {
            Id = id, AccessHash = hashes.GenerateAccessHash(input.UserId, input.AccessHashKeyId, id, AccessHashType.Community),
            Title = row["Title"].AsString, Date = row["Date"].ToInt32(), Photo = new TChatPhotoEmpty(),
            Creator = row["CreatorId"].ToInt64() == input.UserId
        };
    }
}
