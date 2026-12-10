using System.Collections.Concurrent;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Impl;

/// <summary>
/// Allocates strictly contiguous, process-shared user PTS values backed by an atomic MongoDB counter.
/// </summary>
/// <remarks>
/// Replaces per-process HiLo blocks (block size 1000) for user PTS boxes so CommandServer/QueryServer
/// restarts never create +1000 PTS gaps and multiple processes never collide or reorder user PTS.
/// Returns the new highest PTS (matching MTProto <c>(pts, pts_count)</c> semantics and
/// <see cref="MyTelegram.Messenger.Services.Pts.IChannelPtsAllocator"/>).
/// </remarks>
public interface IUserPtsAllocator
{
    /// <summary>
    /// Reserves <paramref name="step"/> consecutive PTS values for <paramref name="userId"/>
    /// and returns the new highest PTS (<c>oldPts + step</c>).
    /// </summary>
    Task<int> NextAsync(
        long userId,
        int step = 1,
        Func<Task<int>>? highestStoredPts = null,
        CancellationToken cancellationToken = default);
}

public sealed class MongoUserPtsAllocator(IMongoDatabase mongoDatabase) : IUserPtsAllocator, ISingletonDependency
{
    public const string CollectionName = "user-pts-counters";

    private readonly ConcurrentDictionary<long, bool> _seeded = new();

    private IMongoCollection<BsonDocument> Collection => mongoDatabase.GetCollection<BsonDocument>(CollectionName);

    public async Task<int> NextAsync(
        long userId,
        int step = 1,
        Func<Task<int>>? highestStoredPts = null,
        CancellationToken cancellationToken = default)
    {
        step = Math.Max(1, step);
        var filter = Builders<BsonDocument>.Filter.Eq("_id", userId);

        if (!_seeded.ContainsKey(userId))
        {
            var seed = await ComputeSeedWatermarkAsync(userId, highestStoredPts, cancellationToken).ConfigureAwait(false);
            var seedUpdate = Builders<BsonDocument>.Update.Max("Value", (long)seed);
            var seedOptions = new UpdateOptions { IsUpsert = true };
            await ExecuteWithDuplicateKeyRetryAsync(
                () => Collection.UpdateOneAsync(filter, seedUpdate, seedOptions, cancellationToken)).ConfigureAwait(false);
            _seeded[userId] = true;
        }

        var incUpdate = Builders<BsonDocument>.Update.Inc("Value", (long)step);
        var incOptions = new FindOneAndUpdateOptions<BsonDocument>
        {
            IsUpsert = true,
            ReturnDocument = ReturnDocument.After
        };

        var counter = await ExecuteWithDuplicateKeyRetryAsync(
            () => Collection.FindOneAndUpdateAsync(filter, incUpdate, incOptions, cancellationToken)).ConfigureAwait(false);

        return checked((int)counter["Value"].ToInt64());
    }

    private async Task<int> ComputeSeedWatermarkAsync(
        long userId,
        Func<Task<int>>? highestStoredPts,
        CancellationToken cancellationToken)
    {
        long watermark = MyTelegramConsts.PtsInitId;

        if (highestStoredPts != null)
        {
            watermark = Math.Max(watermark, await highestStoredPts().ConfigureAwait(false));
        }

        // Check persisted PtsReadModel and UpdatesReadModel in MongoDB so a fresh counter starts
        // seamlessly at the exact last issued PTS without a cutover gap.
        try
        {
            var ptsDoc = await mongoDatabase
                .GetCollection<BsonDocument>("eventflow-ptsreadmodel")
                .Find(Builders<BsonDocument>.Filter.Eq("PeerId", userId))
                .Project(Builders<BsonDocument>.Projection.Include("Pts"))
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (ptsDoc != null && ptsDoc.TryGetValue("Pts", out var ptsVal) && ptsVal.IsNumeric)
            {
                watermark = Math.Max(watermark, ptsVal.ToInt64());
            }
        }
        catch
        {
            // Collection may not exist yet on fresh DB.
        }

        try
        {
            var updateDoc = await mongoDatabase
                .GetCollection<BsonDocument>("eventflow-updatesreadmodel")
                .Find(Builders<BsonDocument>.Filter.Eq("OwnerPeerId", userId))
                .Sort(Builders<BsonDocument>.Sort.Descending("Pts"))
                .Project(Builders<BsonDocument>.Projection.Include("Pts"))
                .Limit(1)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (updateDoc != null && updateDoc.TryGetValue("Pts", out var uPtsVal) && uPtsVal.IsNumeric)
            {
                watermark = Math.Max(watermark, uPtsVal.ToInt64());
            }
        }
        catch
        {
            // Collection may not exist yet on fresh DB.
        }

        return checked((int)watermark);
    }

    private static async Task<T> ExecuteWithDuplicateKeyRetryAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Code == 11000)
        {
            return await operation().ConfigureAwait(false);
        }
        catch (MongoCommandException ex) when (ex.Code == 11000)
        {
            return await operation().ConfigureAwait(false);
        }
    }
}
