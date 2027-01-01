
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Widgets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getWidgetPublicData" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
public sealed class GetWidgetPublicDataHandler(
    IAiMessageAccess messageAccess,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetWidgetPublicData, MyTelegram.Schema.Messages.IWidgetPublicData>
{
    protected override async Task<MyTelegram.Schema.Messages.IWidgetPublicData> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Messages.RequestGetWidgetPublicData obj)
    {
        var (_, rows) = await messageAccess.ReadAsync(input, obj.Peer, [obj.MsgId]);
        var message = rows.Single();
        var currentMedia = message.Media2 ?? message.Media?.ToTObject<IMessageMedia>();
        if (currentMedia is not TMessageMediaWidget || !((TMessageMediaWidget)currentMedia).WidgetId.HasValue)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
        var media = (TMessageMediaWidget)currentMedia!;
        var widgetId = media.WidgetId!.Value;

        var document = await mongoDatabase.GetCollection<BsonDocument>(WidgetDataHelper.SharedWidgetsCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", widgetId))
            .FirstOrDefaultAsync();
        if (document == null)
        {
            WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
        }

        var data = WidgetDataHelper.ReadString(document!, "public_data") ?? string.Empty;
        var hash = document!.TryGetValue("public_data_hash", out var hashValue) && hashValue.IsNumeric
            ? hashValue.ToInt64()
            : media.PublicDataHash ?? 0;
        var period = Math.Clamp(WidgetDataHelper.ReadInt32(document, "public_data_period", WidgetDataHelper.DefaultPeriod),
            WidgetDataHelper.MinPeriod, WidgetDataHelper.MaxPeriod);
        if (obj.Hash == hash)
        {
            return new MyTelegram.Schema.Messages.TWidgetPublicDataNotModified { Period = period };
        }

        return new MyTelegram.Schema.Messages.TWidgetPublicData
        {
            Hash = hash,
            Data = data,
            Period = period
        };
    }
}

