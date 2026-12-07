using System.Buffers;
using System.Buffers.Binary;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Peers a user picked (or created) for a bot's <c>keyboardButtonRequestPeer</c> (either from a
/// reply keyboard message with <see cref="MsgId"/> or a Mini App <c>web_app_request_chat</c> with
/// <c>webapp_req_id</c>), validated by the query server and handed to the command server so message
/// ids come from the command server's HiLo sequence.
/// </summary>
public sealed record BotRequestedPeerEvent(
    long UserId,
    long PermAuthKeyId,
    int Layer,
    long BotUserId,
    int? MsgId,
    int ButtonId,
    IReadOnlyList<Peer> Peers,
    bool IsManagedBotCreated = false,
    bool NameRequested = false,
    bool UsernameRequested = false,
    bool PhotoRequested = false);

/// <inheritdoc />
public sealed class BotRequestedPeerEventDataSerializer : IEventDataSerializer<BotRequestedPeerEvent>, ITransientDependency
{
    private const int HeaderSize = 8 + 8 + 4 + 8 + 4 + 4 + 4 + 1;
    private const int PeerSize = 4 + 8;

    private const byte FlagHasMsgId = 1 << 0;
    private const byte FlagManagedBotCreated = 1 << 1;
    private const byte FlagNameRequested = 1 << 2;
    private const byte FlagUsernameRequested = 1 << 3;
    private const byte FlagPhotoRequested = 1 << 4;

    public void Serialize(IBufferWriter<byte> writer, BotRequestedPeerEvent data)
    {
        var size = HeaderSize + data.Peers.Count * PeerSize;
        var span = writer.GetSpan(size);
        BinaryPrimitives.WriteInt64LittleEndian(span, data.UserId);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], data.PermAuthKeyId);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], data.Layer);
        BinaryPrimitives.WriteInt64LittleEndian(span[20..], data.BotUserId);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], data.MsgId ?? 0);
        BinaryPrimitives.WriteInt32LittleEndian(span[32..], data.ButtonId);
        BinaryPrimitives.WriteInt32LittleEndian(span[36..], data.Peers.Count);
        byte flags = 0;
        if (data.MsgId.HasValue) flags |= FlagHasMsgId;
        if (data.IsManagedBotCreated) flags |= FlagManagedBotCreated;
        if (data.NameRequested) flags |= FlagNameRequested;
        if (data.UsernameRequested) flags |= FlagUsernameRequested;
        if (data.PhotoRequested) flags |= FlagPhotoRequested;
        span[40] = flags;

        var offset = HeaderSize;
        foreach (var peer in data.Peers)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[offset..], (int)peer.PeerType);
            BinaryPrimitives.WriteInt64LittleEndian(span[(offset + 4)..], peer.PeerId);
            offset += PeerSize;
        }

        writer.Advance(size);
    }

    public BotRequestedPeerEvent Deserialize(ReadOnlyMemory<byte> buffer)
    {
        var span = buffer.Span;
        var userId = BinaryPrimitives.ReadInt64LittleEndian(span);
        var permAuthKeyId = BinaryPrimitives.ReadInt64LittleEndian(span[8..]);
        var layer = BinaryPrimitives.ReadInt32LittleEndian(span[16..]);
        var botUserId = BinaryPrimitives.ReadInt64LittleEndian(span[20..]);
        var rawMsgId = BinaryPrimitives.ReadInt32LittleEndian(span[28..]);
        var buttonId = BinaryPrimitives.ReadInt32LittleEndian(span[32..]);
        var count = BinaryPrimitives.ReadInt32LittleEndian(span[36..]);

        // Backward-compatible with payloads written before the flags byte existed.
        var hasFlagsByte = span.Length == HeaderSize + count * PeerSize;
        byte flags = hasFlagsByte ? span[40] : FlagHasMsgId;
        var peerStart = hasFlagsByte ? HeaderSize : 40;

        var peers = new List<Peer>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = peerStart + i * PeerSize;
            peers.Add(new Peer((PeerType)BinaryPrimitives.ReadInt32LittleEndian(span[offset..]),
                BinaryPrimitives.ReadInt64LittleEndian(span[(offset + 4)..])));
        }

        int? msgId = (flags & FlagHasMsgId) != 0 && rawMsgId > 0 ? rawMsgId : null;
        return new BotRequestedPeerEvent(
            userId,
            permAuthKeyId,
            layer,
            botUserId,
            msgId,
            buttonId,
            peers,
            IsManagedBotCreated: (flags & FlagManagedBotCreated) != 0,
            NameRequested: (flags & FlagNameRequested) != 0,
            UsernameRequested: (flags & FlagUsernameRequested) != 0,
            PhotoRequested: (flags & FlagPhotoRequested) != 0);
    }

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}
