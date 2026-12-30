using MongoDB.Driver;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Schema.Serializer;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

[TlObject(Id)]
public sealed class RequestGetShareTheme : IRequest<IShareTheme>
{
    public const uint Id = 0x761b1c73;
    public uint ConstructorId => Id;
    public IInputPeer Peer { get; set; } = null!;

    public void Serialize(IBufferWriter<byte> writer)
    {
        writer.Write(Id);
        writer.Write(Peer);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer) => Peer = buffer.Read<IInputPeer>();
}

/// <summary>Read a peer's QR theme. See https://corefork.telegram.org/api/share-themes</summary>
internal sealed class GetShareThemeHandler(IMongoDatabase database, IPeerHelper peers, IAccessHashHelper2 hashes,
    IUserAppService users, IChannelAppService channels)
    : RpcResultObjectHandler<RequestGetShareTheme, IShareTheme>
{
    protected override async Task<IShareTheme> HandleCoreAsync(IRequestInput input, RequestGetShareTheme obj)
    {
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peers.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType == PeerType.Channel)
            await ShareThemeStore.RequirePublicChannelAsync(channels, peer.PeerId);
        else if (peer.PeerType is not (PeerType.User or PeerType.Self) ||
                 await users.GetAsync(peer.PeerId) is not { IsDeleted: not true })
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        return await ShareThemeStore.ReadAsync(database, peer.PeerId, peer.PeerType == PeerType.Channel)
            ?? new TShareThemeDefault();
    }
}
