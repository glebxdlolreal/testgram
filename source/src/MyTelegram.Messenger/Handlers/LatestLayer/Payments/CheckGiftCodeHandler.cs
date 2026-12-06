using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Obtain information about a <a href="https://corefork.telegram.org/api/giveaways">Telegram Premium giftcode »</a>
/// Possible errors
/// Code Type Description
/// 400 GIFT_SLUG_EXPIRED The specified gift slug has expired.
/// 400 GIFT_SLUG_INVALID The specified slug is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.checkGiftCode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CheckGiftCodeHandler(
    IMongoDatabase mongoDatabase,
    IUserAppService userAppService,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestCheckGiftCode, MyTelegram.Schema.Payments.ICheckedGiftCode>
{
    protected override async Task<MyTelegram.Schema.Payments.ICheckedGiftCode> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestCheckGiftCode obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Slug))
        {
            RpcErrors.RpcErrors400.GiftSlugInvalid.ThrowRpcError();
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName);
        var filter = Builders<BsonDocument>.Filter.Eq("Slug", obj.Slug);
        var code = await collection.Find(filter).FirstOrDefaultAsync();

        if (code == null)
        {
            RpcErrors.RpcErrors400.GiftSlugInvalid.ThrowRpcError();
        }

        // Allow viewing used codes (client shows "Already used" UI); ApplyGiftCodeHandler refuses re-activation.
        var chats = new TVector<IChat>();
        var users = new TVector<IUser>();

        var viaGiveaway = GiveawayDocumentReader.GetBool(code!, "ViaGiveaway");
        var used = GiveawayDocumentReader.GetBool(code!, "Used");
        var channelId = GiveawayDocumentReader.GetInt64(code!, "ChannelId");
        var fromUserId = GiveawayDocumentReader.GetInt64(code!, "FromUserId");
        if (fromUserId <= 0)
        {
            fromUserId = GiveawayDocumentReader.GetInt64(code!, "FromId");
        }

        // Per Telegram spec & Android/iOS/TDLib: ToId identifies the intended recipient (even before activation)
        // so admins can verify winners; for unclaimed codes without a designated recipient it stays null until used.
        var designatedToId = GiveawayDocumentReader.GetNullableInt64(code!, "ToId");
        var usedBy = GiveawayDocumentReader.GetNullableInt64(code!, "UsedBy");
        var toId = designatedToId is > 0
            ? designatedToId
            : (used && usedBy is > 0 ? usedBy : null);

        IPeer? fromPeer = null;
        var userIdsToLoad = new HashSet<long>();

        // Channel peer applies to BOTH giveaway codes (via_giveaway=true) and direct channel gift codes (via_giveaway=false).
        if (channelId > 0)
        {
            var chat = await chatConverterService.GetChannelAsync(input, channelId, false, false, input.Layer, throwIfNotFound: false);
            if (chat != null)
            {
                fromPeer = new TPeerChannel { ChannelId = channelId };
                chats.Add(chat);
            }
        }
        else if (fromUserId > 0)
        {
            fromPeer = new TPeerUser { UserId = fromUserId };
            userIdsToLoad.Add(fromUserId);
        }

        if (toId is > 0)
        {
            userIdsToLoad.Add(toId.Value);
        }

        if (userIdsToLoad.Count > 0)
        {
            var userModels = await userAppService.GetListAsync(userIdsToLoad.ToList());
            foreach (var userModel in userModels)
            {
                users.Add(userConverterService.ToUser(input, userModel, layer: input.Layer));
            }
        }

        // TDLib rejects giveaway_msg_id == 0 or giveaway_msg_id when from_id is not a channel.
        var rawGiveawayMsgId = GiveawayDocumentReader.GetInt32(code!, "GiveawayMsgId");
        int? giveawayMsgId = viaGiveaway && fromPeer is TPeerChannel && rawGiveawayMsgId > 0
            ? rawGiveawayMsgId
            : null;

        var days = GiveawayDocumentReader.ResolveGiftCodeDays(code!);
        var date = GiveawayDocumentReader.GetTimestamp(code!, "Date");
        if (date <= 0)
        {
            date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        var rawUsedDate = GiveawayDocumentReader.GetTimestamp(code!, "UsedDate");
        int? usedDate = used && rawUsedDate > 0 ? rawUsedDate : null;

        return new TCheckedGiftCode
        {
            ViaGiveaway = viaGiveaway,
            FromId = fromPeer,
            GiveawayMsgId = giveawayMsgId,
            ToId = toId,
            Date = date,
            Days = days,
            UsedDate = usedDate,
            Chats = chats,
            Users = users
        };
    }
}
