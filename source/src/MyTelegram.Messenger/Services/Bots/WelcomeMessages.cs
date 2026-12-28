using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema.Ephemeral;
using RequestSendMessage = MyTelegram.Schema.Ephemeral.RequestSendMessage;
using RequestEditMessage = MyTelegram.Schema.Ephemeral.RequestEditMessage;

namespace MyTelegram.Messenger.Services.Bots;

// One bounded, ordered list per chat. The opaque hash is also the compare-and-swap
// version: a stale edit must never undo another administrator's delete.
internal sealed class WelcomeMessages(IMongoDatabase database, EphemeralStore store)
{
    private readonly IMongoCollection<BsonDocument> rows = database.GetCollection<BsonDocument>("ephemeral_welcome_messages");

    internal sealed record Snapshot(long Hash, List<TEphemeralMessage> Messages);

    public Task<bool> AnyAsync(long chat) =>
        rows.Find(new BsonDocument { ["_id"] = chat, ["Messages.0"] = new BsonDocument("$exists", true) }).AnyAsync();

    public async Task<Snapshot> ReadAsync(long chat)
    {
        var row = await rows.Find(new BsonDocument("_id", chat)).FirstOrDefaultAsync();
        if (row == null) return new(0, []);
        var messages = row["Messages"].AsBsonArray.Select(m =>
            store.Decode(chat, m["Id"].ToInt32(), m["Body"].AsBsonBinaryData.Bytes)).ToList();
        return new(row["Hash"].ToInt64(), messages);
    }

    public async Task SaveAsync(long chat, Snapshot snapshot)
    {
        var filter = new BsonDocument { ["_id"] = chat, ["Hash"] = snapshot.Hash };
        var updated = new BsonDocument
        {
            ["_id"] = chat, ["Hash"] = Random.Shared.NextInt64(1, long.MaxValue),
            ["Messages"] = new BsonArray(snapshot.Messages.Select(m => new BsonDocument
            {
                ["Id"] = m.Id, ["Body"] = new BsonBinaryData((byte[])store.Encode(chat, m)!)
            }))
        };
        try
        {
            var write = await rows.ReplaceOneAsync(filter, updated, new ReplaceOptions { IsUpsert = snapshot.Hash == 0 });
            if (write.MatchedCount == 1 || write.UpsertedId != null) return;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another writer created the first list.
        }
        new RpcError(409, "WELCOME_MESSAGES_CHANGED").ThrowRpcError();
    }
}

public interface IWelcomeDelivery
{
    Task DeliverAsync(long chat, long receiver);
}

internal sealed class WelcomeDelivery(IMongoDatabase database, EphemeralStore store, IObjectMessageSender sender,
    IAppConfigHelper config, ILogger<WelcomeDelivery> logger) : IWelcomeDelivery, ITransientDependency
{
    public async Task DeliverAsync(long chat, long receiver)
    {
        if (BotCommunication.IsBot(receiver) || config.GetInt32Value("ephemeral_welcome_messages_max", 0) <= 0) return;
        try
        {
            var list = await new WelcomeMessages(database, store).ReadAsync(chat);
            if (list.Messages.Count == 0) return;
            var now = DateTime.UtcNow.ToTimestamp();
            var updates = new TUpdates { Date = now, Seq = 0, Chats = [], Users = [], Updates = [] };
            foreach (var message in list.Messages)
            {
                message.WelcomeTemplate = false;
                message.ReceiverId = receiver;
                message.Date = now;
                await store.CreateAsync(chat, chat, Random.Shared.NextInt64(), message);
                updates.Updates.Add(new TUpdateNewEphemeralMessage { Message = message });
            }
            await sender.PushMessageToPeerAsync(receiver.ToUserPeer(), updates);
        }
        catch (Exception ex)
        {
            // A temporary delivery failure must not reject a committed membership event.
            logger.LogError(ex, "Cannot deliver welcome messages for {Chat}", chat);
        }
    }
}

internal sealed partial class EphemeralService
{
    private WelcomeMessages Templates => new(database, store);
    private int WelcomeLimit => config.GetInt32Value("ephemeral_welcome_messages_max", 0);

    public async Task<bool> HasWelcomeAsync(long chat) => WelcomeLimit > 0 && await Templates.AnyAsync(chat);

    private async Task<Peer> WelcomePeerAsync(IRequestInput input, IInputPeer? target)
    {
        if (WelcomeLimit <= 0) Services.Ai.AiTextService.FeatureDisabledError.ThrowRpcError();
        var peer = await PeerAsync(input, target);
        var chat = await queries.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
        if (chat is not { IsDeleted: false, IsMonoforum: false } || peers.GetPeerType(peer.PeerId) != peer.PeerType)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        if (chat!.CreatorId != input.UserId &&
            (!chat.AdminList.Any(a => a.UserId == input.UserId && a.AdminRights.ManageWelcomeMessages) ||
             await queries.ProcessAsync(new GetChannelMemberByUserIdQuery(peer.PeerId, input.UserId))
                 is not { Left: false, Kicked: false }))
            RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
        return peer;
    }

    public async Task<IWelcomeMessages> GetWelcomeAsync(IRequestInput input, RequestGetWelcomeMessages obj)
    {
        var peer = await WelcomePeerAsync(input, obj.Peer);
        var list = await Templates.ReadAsync(peer.PeerId);
        if (obj.Hash != 0 && obj.Hash == list.Hash) return new TWelcomeMessagesNotModified();
        return new TWelcomeMessages { Hash = list.Hash, Messages = [.. list.Messages] };
    }

    private async Task<IUpdates> AddWelcomeAsync(IRequestInput input, RequestSendMessage obj)
    {
        var peer = await WelcomePeerAsync(input, obj.Peer);
        if (obj.ReceiverId is not TInputUserEmpty || obj.Anchor || obj.QueryId != null || obj.ReplyTo != null)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        var list = await Templates.ReadAsync(peer.PeerId);
        if (list.Messages.Count >= WelcomeLimit) new RpcError(400, "WELCOME_MESSAGES_TOO_MUCH").ThrowRpcError();
        var message = new TEphemeralMessage
        {
            // A template belongs to the chat. Never expose an anonymous administrator to a new member.
            WelcomeTemplate = true, PeerId = peer.ToPeer(),
            FromId = BotCommunication.IsBot(input.UserId) ? new TPeerUser { UserId = input.UserId } : peer.ToPeer(),
            Date = Now, Message = obj.Message, InvertMedia = obj.InvertMedia, Noforwards = obj.Noforwards
        };
        await ApplyAsync(input, peer, message, obj.Message, obj.Entities, obj.Media, obj.ReplyMarkup, obj.RichMessage, []);
        message.Id = await store.AllocateAsync(peer.PeerId, input.UserId, obj.RandomId);
        list.Messages.Add(message);
        await Templates.SaveAsync(peer.PeerId, list);
        return await PublishWelcomeAsync(input, peer, new TUpdateNewEphemeralMessage { Message = message },
            new TUpdateMessageID { RandomId = obj.RandomId, Id = message.Id });
    }

    private async Task<IUpdates> EditWelcomeAsync(IRequestInput input, RequestEditMessage obj)
    {
        var peer = await WelcomePeerAsync(input, obj.Peer);
        if (obj.ReceiverId is not TInputUserEmpty) RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        var list = await Templates.ReadAsync(peer.PeerId);
        var message = list.Messages.Find(m => m.Id == obj.Id);
        if (message == null) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        var before = message!.ToBytes();
        message!.InvertMedia = obj.InvertMedia;
        await ApplyAsync(input, peer, message, obj.Message, obj.Entities, obj.Media, obj.ReplyMarkup, obj.RichMessage, []);
        if (before.AsSpan().SequenceEqual(message.ToBytes())) new RpcError(400, "MESSAGE_NOT_MODIFIED").ThrowRpcError();
        await Templates.SaveAsync(peer.PeerId, list);
        return await PublishWelcomeAsync(input, peer, new TUpdateEditEphemeralMessage { Message = message });
    }

    public async Task<IBool> DeleteWelcomeAsync(IRequestInput input, IInputPeer target, int? id)
    {
        var peer = await WelcomePeerAsync(input, target);
        var list = await Templates.ReadAsync(peer.PeerId);
        var ids = list.Messages.Where(m => id == null || m.Id == id).Select(m => m.Id).ToList();
        if (id.HasValue && ids.Count == 0) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        if (ids.Count > 0)
        {
            list.Messages.RemoveAll(m => id == null || m.Id == id);
            await Templates.SaveAsync(peer.PeerId, list);
            await PublishWelcomeAsync(input, peer, new TUpdateDeleteEphemeralMessages { Peer = peer.ToPeer(), Ids = [.. ids] });
        }
        return new TBoolTrue();
    }

    private async Task<IUpdates> PublishWelcomeAsync(IRequestInput input, Peer peer, IUpdate update, TUpdateMessageID? mapping = null)
    {
        var result = new TUpdates { Date = Now, Seq = 0, Chats = [], Users = [], Updates = [update] };
        await sender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), result, input.PermAuthKeyId);
        if (peer.PeerType == PeerType.Channel)
            await sender.PushMessageToPeerAsync(peer, new TUpdates
            {
                Date = Now, Seq = 0, Chats = [], Users = [], Updates = [new TUpdateChannel { ChannelId = peer.PeerId }]
            });
        return mapping == null ? result : new TUpdates
        {
            Date = result.Date, Seq = 0, Chats = [], Users = [], Updates = [mapping, update]
        };
    }
}
