// ReSharper disable All

namespace MyTelegram.Schema.Messages.LayerN;

/// <summary>
/// Change the chat theme of a certain chat (Layer 132-213 constructor).
/// <para>See <a href="https://corefork.telegram.org/method/messages.setChatTheme" /></para>
/// </summary>
[TlObject(0xe63be13f)]
public sealed class RequestSetChatTheme : IRequest<MyTelegram.Schema.IUpdates>
{
    public uint ConstructorId => 0xe63be13f;

    /// <summary>
    /// Private chat, group, or channel where to change theme
    /// See <a href="https://corefork.telegram.org/type/InputPeer" />
    /// </summary>
    public MyTelegram.Schema.IInputPeer Peer { get; set; }

    /// <summary>
    /// Emoji identifying a specific chat theme, or empty string to clear the chat theme
    /// </summary>
    public string Emoticon { get; set; }

    public void ComputeFlag()
    {
    }

    public void Serialize(IBufferWriter<byte> writer)
    {
        ComputeFlag();
        writer.Write(ConstructorId);
        writer.Write(Peer);
        writer.Write(Emoticon);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        Peer = buffer.Read<MyTelegram.Schema.IInputPeer>();
        Emoticon = buffer.ReadString();
    }

    public int GetLength()
    {
        return 4 + Peer.GetLength() + Emoticon.GetTLLength();
    }
}
