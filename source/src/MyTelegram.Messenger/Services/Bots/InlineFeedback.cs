using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

internal static class InlineFeedback
{
    // BotFather sends the denominator of the sampling rate. Zero opts out.
    internal static int Denominator(BsonDocument? state) => state?.GetValue("InlineFeedback", 0) switch
    {
        { IsNumeric: true } value when value.ToDouble() is 1 or 10 or 100 or 1000 => value.ToInt32(),
        _ => 0
    };

    internal static async Task<bool> ShouldNotifyAsync(IMongoDatabase database, long botId)
    {
        var state = await database.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(new BsonDocument { { "BotUserId", botId }, { "InlineEnabled", true } })
            .Project(Builders<BsonDocument>.Projection.Include("InlineFeedback"))
            .FirstOrDefaultAsync();
        var rate = Denominator(state);
        return rate > 0 && Random.Shared.Next(rate) == 0;
    }
}
