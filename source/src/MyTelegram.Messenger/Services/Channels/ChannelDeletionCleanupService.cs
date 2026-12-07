using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Channels;

/// <summary>
/// Cleans up dialog and membership read models when a channel/supergroup is deleted so deleted
/// channels never linger in <c>messages.getDialogs</c>, <c>messages.getPeerDialogs</c>, or
/// <c>updates.getDifference</c>.
/// </summary>
public interface IChannelDeletionCleanupService
{
    Task CleanupDeletedChannelAsync(long channelId, CancellationToken cancellationToken = default);
}

public sealed class ChannelDeletionCleanupService(IMongoDatabase mongoDatabase)
    : IChannelDeletionCleanupService, ITransientDependency
{
    public const string DialogCollectionName = "eventflow-dialogreadmodel";
    public const string ChannelMemberCollectionName = "eventflow-channelmemberreadmodel";

    public async Task CleanupDeletedChannelAsync(long channelId, CancellationToken cancellationToken = default)
    {
        var dialogCollection = mongoDatabase.GetCollection<BsonDocument>(DialogCollectionName);
        var dialogFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ToPeerType", (int)PeerType.Channel),
            Builders<BsonDocument>.Filter.Eq("ToPeerId", channelId),
            Builders<BsonDocument>.Filter.Ne("IsDeleted", true));
        await dialogCollection.UpdateManyAsync(
            dialogFilter,
            Builders<BsonDocument>.Update.Set("IsDeleted", true),
            cancellationToken: cancellationToken);

        var memberCollection = mongoDatabase.GetCollection<BsonDocument>(ChannelMemberCollectionName);
        var memberFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("ChannelId", channelId),
            Builders<BsonDocument>.Filter.Ne("Left", true));
        await memberCollection.UpdateManyAsync(
            memberFilter,
            Builders<BsonDocument>.Update.Set("Left", true),
            cancellationToken: cancellationToken);

        await FactCheckHelper.DeleteByOwnerAsync(mongoDatabase, channelId, cancellationToken);
    }
}
