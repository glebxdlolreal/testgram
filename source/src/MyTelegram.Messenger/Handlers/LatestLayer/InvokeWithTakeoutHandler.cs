using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services;

namespace MyTelegram.Messenger.Handlers;

/// <summary>
/// Invoke a method within a <a href="https://corefork.telegram.org/api/takeout">takeout session, see here » for more info</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/invokeWithTakeout"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class InvokeWithTakeoutHandler(
    IHandlerHelper handlerHelper,
    IMongoDatabase mongoDatabase)
    : BaseObjectHandler<MyTelegram.Schema.RequestInvokeWithTakeout, IObject>
{
    protected override async Task<IObject> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.RequestInvokeWithTakeout obj)
    {
        if (obj.Query == null)
        {
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        }

        if (obj.TakeoutId <= 0)
        {
            RpcErrors.RpcErrors400.TakeoutInvalid.ThrowRpcError();
        }

        var session = await mongoDatabase.GetCollection<BsonDocument>("takeout_sessions")
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", obj.TakeoutId),
                Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
                Builders<BsonDocument>.Filter.Eq("Active", true),
                Builders<BsonDocument>.Filter.Gt("ExpiresAt", DateTime.UtcNow)))
            .FirstOrDefaultAsync();
        if (session == null)
        {
            RpcErrors.RpcErrors400.TakeoutInvalid.ThrowRpcError();
        }

        var scope = new TakeoutSessionScope(
            TakeoutId: obj.TakeoutId,
            Contacts: ReadBool(session!, "Contacts"),
            MessageUsers: ReadBool(session!, "MessageUsers"),
            MessageChats: ReadBool(session!, "MessageChats"),
            MessageMegagroups: ReadBool(session!, "MessageMegagroups"),
            MessageChannels: ReadBool(session!, "MessageChannels"),
            Files: ReadBool(session!, "Files"),
            FileMaxSize: ReadInt64(session!, "FileMaxSize"));

        using (TakeoutContext.Enter(scope))
        {
            return await SubQueryExecutor.ExecuteInnerAsync(handlerHelper, input, obj.Query!);
        }
    }

    private static bool ReadBool(BsonDocument doc, string field) =>
        doc.TryGetValue(field, out var val) && val.IsBoolean && val.AsBoolean;

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0L;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0L
        };
    }
}
