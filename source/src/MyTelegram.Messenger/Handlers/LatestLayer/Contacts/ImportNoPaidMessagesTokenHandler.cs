using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.PaidMessages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>Redeems a paid-message exemption from its issuer. See https://corefork.telegram.org/method/contacts.importNoPaidMessagesToken</summary>
internal sealed class ImportNoPaidMessagesTokenHandler(IMongoDatabase database, IPeerHelper peers,
    IAccessHashHelper2 hashes, IFromMessagePeerResolver fromMessage, IUserConverterService users,
    IPeerSettingsService settings)
    : RpcResultObjectHandler<RequestImportNoPaidMessagesToken, IUser>
{
    protected override async Task<IUser> HandleCoreAsync(IRequestInput input, RequestImportNoPaidMessagesToken obj)
    {
        long owner;
        if (obj.UserId is TInputUserFromMessage cited)
            owner = await fromMessage.ResolveUserIdAsync(input, cited.Peer, cited.MsgId, cited.UserId);
        else
        {
            await hashes.CheckAccessHashAsync(input, obj.UserId);
            owner = peers.GetPeer(obj.UserId, input.UserId).PeerId;
        }
        if (!await NoPaidMessagesTokens.CheckAsync(database, owner, obj.Token, CurrentDate))
            RpcErrors.RpcErrors400.ImportTokenInvalid.ThrowRpcError();

        var user = await users.GetUserAsync(input, owner, skipSetContactProperties: false);
        var result = await database.GetCollection<BsonDocument>("paid_messages_exceptions").UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", $"exception-{owner}-{input.UserId}"),
            Builders<BsonDocument>.Update.SetOnInsert("OwnerUserId", owner).SetOnInsert("TargetUserId", input.UserId)
                .SetOnInsert("CreatedAt", (long)CurrentDate), new UpdateOptions { IsUpsert = true });
        if (result.UpsertedId != null)
            await settings.PushUpdateAsync(owner, input.UserId.ToUserPeer(), layer: input.Layer);
        return user;
    }
}
