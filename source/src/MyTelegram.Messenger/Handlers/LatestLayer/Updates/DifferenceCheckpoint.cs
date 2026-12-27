using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema.Updates;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Updates;

// Telegram has no global_seq_no field in getDifference. Keep the start of the last page
// until the caller echoes its state. A lost response can be rebuilt after process restart.
internal sealed class DifferenceCheckpoint(IMongoDatabase database, long userId, long permAuthKeyId)
{
    private readonly IMongoCollection<BsonDocument> _store = database.GetCollection<BsonDocument>("difference_checkpoints");
    private readonly string _id = $"{userId}:{permAuthKeyId}";

    // Telegram Desktop sends qts = -1 until it receives a non-zero value.
    private static int ClientQts(RequestGetDifference request) => Math.Max(0, request.Qts);

    public async Task<long> ResumeAsync(RequestGetDifference request, long fallback)
    {
        var row = await _store.Find(Builders<BsonDocument>.Filter.Eq("_id", _id)).FirstOrDefaultAsync();
        if (row == null) return fallback;
        var acknowledged = request.Date >= row["Date"].ToInt32() && request.Pts >= row["Pts"].ToInt32()
            && ClientQts(request) >= row["Qts"].ToInt32();
        return row[acknowledged ? "End" : "Start"].ToInt64();
    }

    public async Task RecordAsync(RequestGetDifference request, TState state, long start, long end)
    {
        // A page consisting only of channel or draft updates may otherwise echo the exact
        // same pts/qts/date tuple, making a retry indistinguishable from a continuation.
        if (request.Pts == state.Pts && ClientQts(request) == state.Qts && request.Date < int.MaxValue)
            state.Date = Math.Max(state.Date, request.Date + 1);
        var filter = Builders<BsonDocument>.Filter;
        var update = Builders<BsonDocument>.Update.Set("Start", start).Set("End", end)
            .Set("Date", state.Date).Set("Pts", state.Pts).Set("Qts", state.Qts);
        try
        {
            await _store.UpdateOneAsync(filter.Eq("_id", _id) & filter.Lte("End", end), update,
                new UpdateOptions { IsUpsert = true });
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Code == 11000)
        {
            // A newer page has won the conditional upsert. Never move its checkpoint backwards.
        }
    }
}

internal static class PublishedUpdates
{
    // Only read EventFlow projections. Old installations can have a PTS baseline predating the journal.
    internal static async Task<int> HighestAsync(IMongoDatabase database, long owner, bool bot, int baseline = 0)
    {
        var rows = database.GetCollection<BsonDocument>("eventflow-updatesreadmodel");
        var field = bot ? "MessageId" : "Pts";
        var filter = new BsonDocument { { "OwnerPeerId", owner }, { field, new BsonDocument("$gt", 0) } };
        if (bot) filter.Add("UpdatesType", (int)UpdatesType.BotQtsUpdates);
        var row = await rows.Find(filter).Sort(new BsonDocument(field, -1))
            .Project(new BsonDocument(field, 1)).FirstOrDefaultAsync();
        return row == null ? baseline : row[field].ToInt32();
    }
}
