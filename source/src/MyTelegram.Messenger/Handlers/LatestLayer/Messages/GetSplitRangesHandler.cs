using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get message ranges for saving the user's chat history
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getSplitRanges"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSplitRangesHandler(
    IMongoDatabase mongoDatabase,
    IOptionsMonitor<TakeoutOptions>? takeoutOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetSplitRanges, TVector<MyTelegram.Schema.IMessageRange>>
{
    private const int DefaultSplitRangeSize = 100_000;

    protected override async Task<TVector<MyTelegram.Schema.IMessageRange>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetSplitRanges obj)
    {
        var configuredSize = takeoutOptions?.CurrentValue.SplitRangeSize ?? DefaultSplitRangeSize;
        var splitRangeSize = configuredSize > 0 ? configuredSize : DefaultSplitRangeSize;

        var collection = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("OwnerPeerId", input.UserId),
            Builders<BsonDocument>.Filter.Ne("IsQuickReplyMessage", true));
        var projection = Builders<BsonDocument>.Projection.Include("MessageId");

        var firstDoc = await collection.Find(filter)
            .Sort(Builders<BsonDocument>.Sort.Ascending("MessageId"))
            .Project(projection)
            .Limit(1)
            .FirstOrDefaultAsync();

        if (firstDoc == null)
        {
            return [new TMessageRange { MinId = 1, MaxId = int.MaxValue }];
        }

        var lastDoc = await collection.Find(filter)
            .Sort(Builders<BsonDocument>.Sort.Descending("MessageId"))
            .Project(projection)
            .Limit(1)
            .FirstOrDefaultAsync();

        var minId = Math.Max(1, ReadInt32(firstDoc, "MessageId"));
        var maxId = Math.Max(minId, lastDoc != null ? ReadInt32(lastDoc, "MessageId") : minId);

        if ((long)maxId - minId < splitRangeSize)
        {
            return [new TMessageRange { MinId = 1, MaxId = int.MaxValue }];
        }

        var ranges = new TVector<IMessageRange>();
        long start = 1;
        while (start + splitRangeSize <= maxId)
        {
            var end = (int)Math.Min(int.MaxValue - 1, start + splitRangeSize - 1);
            if (end >= minId)
            {
                ranges.Add(new TMessageRange { MinId = (int)start, MaxId = end });
            }

            start += splitRangeSize;
        }

        // The final range always extends to int.MaxValue so newly arriving messages and
        // tdesktop's useOnlyLastSplit() channel export remain covered.
        ranges.Add(new TMessageRange { MinId = (int)Math.Min(start, int.MaxValue), MaxId = int.MaxValue });
        return ranges;
    }

    private static int ReadInt32(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            BsonType.Double => (int)value.AsDouble,
            _ => 0
        };
    }
}
