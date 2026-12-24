using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MongoDB.Bson;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

[BsonIgnoreExtraElements]
internal sealed class PromoDataDismissalDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public long UserId { get; set; }
    public long PeerId { get; set; }
    public int PeerType { get; set; }
    public string PsaType { get; set; } = string.Empty;
    public int DismissedAt { get; set; }
}

/// <summary>
/// Hide MTProxy/Public Service Announcement information
/// <para><c>See <a href="https://corefork.telegram.org/method/help.hidePromoData"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class HidePromoDataHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestHidePromoData, IBool>
{
    public const string CollectionName = "promo_data_dismissals";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestHidePromoData obj)
    {
        var peer = obj.Peer is null or TInputPeerEmpty
            ? null
            : peerHelper.GetPeer(obj.Peer, input.UserId);

        var peerId = peer?.PeerId ?? 0L;
        var peerType = peer != null ? (int)peer.PeerType : 0;
        var config = await PromoDataConfig.LoadAsync(mongoDatabase);
        var psaType = config?.GetValue("Proxy", false).ToBoolean() == true
            ? string.Empty
            : config?.GetValue("PsaType", "").AsString ?? string.Empty;

        var doc = new PromoDataDismissalDocument
        {
            Id = $"{input.UserId}:{peerId}:{psaType}",
            UserId = input.UserId,
            PeerId = peerId,
            PeerType = peerType,
            PsaType = psaType,
            DismissedAt = CurrentDate
        };

        var collection = mongoDatabase.GetCollection<PromoDataDismissalDocument>(CollectionName);
        await collection.ReplaceOneAsync(
            x => x.Id == doc.Id,
            doc,
            new ReplaceOptions { IsUpsert = true });

        return new TBoolTrue();
    }
}
