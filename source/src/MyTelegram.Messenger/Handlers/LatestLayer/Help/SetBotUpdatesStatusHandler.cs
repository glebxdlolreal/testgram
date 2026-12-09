using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

[BsonIgnoreExtraElements]
internal sealed class BotUpdatesStatusDocument
{
    [BsonId]
    public long BotId { get; set; }

    public int PendingUpdatesCount { get; set; }
    public string Message { get; set; } = string.Empty;
    public int UpdatedAt { get; set; }
}

/// <summary>
/// Informs the server about the number of pending bot updates if they haven't been processed for a long time; for bots only
/// Possible errors
/// Code Type Description
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.setBotUpdatesStatus"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SetBotUpdatesStatusHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestSetBotUpdatesStatus, IBool>
{
    public const string CollectionName = "bot_updates_status";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestSetBotUpdatesStatus obj)
    {
        if (!peerHelper.IsBotUser(input.UserId))
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        var doc = new BotUpdatesStatusDocument
        {
            BotId = input.UserId,
            PendingUpdatesCount = Math.Max(0, obj.PendingUpdatesCount),
            Message = obj.Message ?? string.Empty,
            UpdatedAt = CurrentDate
        };

        var collection = mongoDatabase.GetCollection<BotUpdatesStatusDocument>(CollectionName);
        await collection.ReplaceOneAsync(
            x => x.BotId == input.UserId,
            doc,
            new ReplaceOptions { IsUpsert = true });

        return new TBoolTrue();
    }
}
