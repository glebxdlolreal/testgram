using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Impl;

/// <summary>
/// Allocates globally monotonic, process-shared <c>GlobalSeqNo</c> values backed by an atomic MongoDB counter.
/// </summary>
/// <remarks>
/// Replaces per-process HiLo blocks (block size 10000) so CommandServer and QueryServer never
/// issue colliding or out-of-order <c>GlobalSeqNo</c> cursors for <c>updates.getDifference</c>.
/// </remarks>
public interface IGlobalSeqNoAllocator
{
    Task<long> NextAsync(int step = 1, CancellationToken cancellationToken = default);
}

public sealed class MongoGlobalSeqNoAllocator(IMongoDatabase mongoDatabase) : IGlobalSeqNoAllocator, ISingletonDependency
{
    public const string CollectionName = "global-seqno-counter";
    private const long CounterId = 0L;
    private const long LegacyHiLoBlockSize = 10_000L;

    private volatile bool _seeded;

    private IMongoCollection<BsonDocument> Collection => mongoDatabase.GetCollection<BsonDocument>(CollectionName);

    public async Task<long> NextAsync(int step = 1, CancellationToken cancellationToken = default)
    {
        step = Math.Max(1, step);
        var filter = Builders<BsonDocument>.Filter.Eq("_id", CounterId);

        if (!_seeded)
        {
            var seed = await ComputeSeedWatermarkAsync(cancellationToken).ConfigureAwait(false);
            var seedUpdate = Builders<BsonDocument>.Update.Max("Value", seed);
            var seedOptions = new UpdateOptions { IsUpsert = true };
            await ExecuteWithDuplicateKeyRetryAsync(
                () => Collection.UpdateOneAsync(filter, seedUpdate, seedOptions, cancellationToken)).ConfigureAwait(false);
            _seeded = true;
        }

        var incUpdate = Builders<BsonDocument>.Update.Inc("Value", (long)step);
        var incOptions = new FindOneAndUpdateOptions<BsonDocument>
        {
            IsUpsert = true,
            ReturnDocument = ReturnDocument.After
        };

        var counter = await ExecuteWithDuplicateKeyRetryAsync(
            () => Collection.FindOneAndUpdateAsync(filter, incUpdate, incOptions, cancellationToken)).ConfigureAwait(false);

        return counter["Value"].ToInt64();
    }

    private async Task<long> ComputeSeedWatermarkAsync(CancellationToken cancellationToken)
    {
        long watermark = 0;

        try
        {
            var seqDoc = await mongoDatabase
                .GetCollection<BsonDocument>("eventflow.counter")
                .Find(Builders<BsonDocument>.Filter.Eq("_id", "GlobalSeqNo-0"))
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (seqDoc != null)
            {
                if (seqDoc.TryGetValue("seq", out var seqVal) && seqVal.IsNumeric)
                {
                    watermark = Math.Max(watermark, seqVal.ToInt64() * LegacyHiLoBlockSize);
                }
                else if (seqDoc.TryGetValue("Seq", out var seqValUpper) && seqValUpper.IsNumeric)
                {
                    watermark = Math.Max(watermark, seqValUpper.ToInt64() * LegacyHiLoBlockSize);
                }
            }
        }
        catch
        {
        }

        try
        {
            var maxUpdate = await mongoDatabase
                .GetCollection<BsonDocument>("eventflow-updatesreadmodel")
                .Find(Builders<BsonDocument>.Filter.Empty)
                .Sort(Builders<BsonDocument>.Sort.Descending("GlobalSeqNo"))
                .Project(Builders<BsonDocument>.Projection.Include("GlobalSeqNo"))
                .Limit(1)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (maxUpdate != null && maxUpdate.TryGetValue("GlobalSeqNo", out var gVal) && gVal.IsNumeric)
            {
                watermark = Math.Max(watermark, gVal.ToInt64());
            }
        }
        catch
        {
        }

        try
        {
            var maxPts = await mongoDatabase
                .GetCollection<BsonDocument>("eventflow-ptsreadmodel")
                .Find(Builders<BsonDocument>.Filter.Empty)
                .Sort(Builders<BsonDocument>.Sort.Descending("GlobalSeqNo"))
                .Project(Builders<BsonDocument>.Projection.Include("GlobalSeqNo"))
                .Limit(1)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (maxPts != null && maxPts.TryGetValue("GlobalSeqNo", out var pVal) && pVal.IsNumeric)
            {
                watermark = Math.Max(watermark, pVal.ToInt64());
            }
        }
        catch
        {
        }

        return watermark;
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
