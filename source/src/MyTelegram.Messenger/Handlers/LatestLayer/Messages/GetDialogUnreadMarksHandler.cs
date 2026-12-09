using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get dialogs manually marked as unread.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getDialogUnreadMarks"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetDialogUnreadMarksHandler(
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetDialogUnreadMarks, TVector<MyTelegram.Schema.IDialogPeer>>
{
    private const string DialogReadModelCollection = "eventflow-dialogreadmodel";

    protected override async Task<TVector<MyTelegram.Schema.IDialogPeer>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetDialogUnreadMarks obj)
    {
        if (obj.ParentPeer == null)
        {
            var filter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("OwnerId", input.UserId),
                Builders<BsonDocument>.Filter.Eq("UnreadMark", true),
                Builders<BsonDocument>.Filter.Ne("IsDeleted", true));

            var docs = await mongoDatabase.GetCollection<BsonDocument>(DialogReadModelCollection)
                .Find(filter)
                .Project(Builders<BsonDocument>.Projection.Include("ToPeerType").Include("ToPeerId"))
                .ToListAsync();

            var dialogPeers = new TVector<IDialogPeer>();
            foreach (var doc in docs)
            {
                if (!TryReadPeer(doc, out var peerType, out var peerId) || peerId <= 0)
                {
                    continue;
                }

                dialogPeers.Add(new TDialogPeer
                {
                    Peer = peerHelper.ToPeer(peerType, peerId)
                });
            }

            return dialogPeers;
        }

        var parentPeer = peerHelper.GetPeer(obj.ParentPeer, input.UserId);
        if (parentPeer.PeerType != PeerType.Channel)
        {
            return [];
        }

        var monoforum = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(parentPeer.PeerId));
        if (monoforum == null || !monoforum.IsMonoforum)
        {
            return [];
        }

        var peers = await MonoForumTopicStateHelper.GetUnreadMarkedPeersAsync(mongoDatabase, parentPeer.PeerId, input.UserId);
        return new TVector<IDialogPeer>(peers.Select(p => (IDialogPeer)new TDialogPeer { Peer = GetSavedDialogsHandler.ToSchemaPeer(p) }));
    }

    private static bool TryReadPeer(BsonDocument doc, out PeerType peerType, out long peerId)
    {
        peerType = PeerType.Empty;
        peerId = 0;

        if (!doc.TryGetValue("ToPeerId", out var idVal) || idVal.IsBsonNull)
        {
            return false;
        }

        peerId = idVal.BsonType switch
        {
            BsonType.Int64 => idVal.AsInt64,
            BsonType.Int32 => idVal.AsInt32,
            BsonType.Double => (long)idVal.AsDouble,
            _ => 0
        };

        if (peerId <= 0)
        {
            return false;
        }

        if (!doc.TryGetValue("ToPeerType", out var typeVal) || typeVal.IsBsonNull)
        {
            return false;
        }

        switch (typeVal.BsonType)
        {
            case BsonType.Int32:
                peerType = (PeerType)typeVal.AsInt32;
                return peerType != PeerType.Empty;
            case BsonType.Int64:
                peerType = (PeerType)typeVal.AsInt64;
                return peerType != PeerType.Empty;
            case BsonType.Double:
                peerType = (PeerType)(int)typeVal.AsDouble;
                return peerType != PeerType.Empty;
            case BsonType.String:
                return Enum.TryParse(typeVal.AsString, ignoreCase: true, out peerType) && peerType != PeerType.Empty;
            default:
                return false;
        }
    }
}
