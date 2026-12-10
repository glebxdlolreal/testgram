// ReSharper disable All

namespace MyTelegram.Schema.Messages.LayerN;

/// <summary>
/// Enable or disable <a href="https://corefork.telegram.org/api/content-protection">content protection</a> on a channel, chat, or private conversation (Layer 135-222 constructor).
/// <para>See <a href="https://corefork.telegram.org/method/messages.toggleNoForwards" /></para>
/// </summary>
[TlObject(0xb11eafa2)]
public sealed class RequestToggleNoForwards : IRequest<MyTelegram.Schema.IUpdates>
{
    public uint ConstructorId => 0xb11eafa2;

    /// <summary>
    /// The chat, channel, or user
    /// See <a href="https://corefork.telegram.org/type/InputPeer" />
    /// </summary>
    public MyTelegram.Schema.IInputPeer Peer { get; set; }

    /// <summary>
    /// Enable or disable content protection
    /// See <a href="https://corefork.telegram.org/type/Bool" />
    /// </summary>
    public bool Enabled { get; set; }

    public void ComputeFlag()
    {
    }

    public void Serialize(IBufferWriter<byte> writer)
    {
        ComputeFlag();
        writer.Write(ConstructorId);
        writer.Write(Peer);
        writer.Write(Enabled);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        Peer = buffer.Read<MyTelegram.Schema.IInputPeer>();
        Enabled = buffer.Read();
    }

    public int GetLength()
    {
        return 4 + Peer.GetLength() + 4;
    }
}
