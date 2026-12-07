// ReSharper disable All

namespace MyTelegram.Schema.Contacts.LayerN;

/// <summary>
/// Returns users/chats found by username substring with optional broadcasts/bots filter (Layer 226+ constructor).
/// <para>See <a href="https://corefork.telegram.org/method/contacts.search" /></para>
/// </summary>
[TlObject(0x05f58d0f)]
public sealed partial class RequestSearch : IRequest<MyTelegram.Schema.Contacts.IFound>
{
    public uint ConstructorId => 0x05f58d0f;

    public int Flags { get; set; }

    public bool Broadcasts { get; set; }

    public bool Bots { get; set; }

    public string Q { get; set; } = string.Empty;

    public int Limit { get; set; }

    public void ComputeFlag()
    {
        if (Broadcasts) { Flags = Flags.SetBit(0); }
        if (Bots) { Flags = Flags.SetBit(1); }
    }

    public void Serialize(IBufferWriter<byte> writer)
    {
        ComputeFlag();
        writer.Write(ConstructorId);
        writer.Write(Flags);
        writer.Write(Q);
        writer.Write(Limit);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        Flags = buffer.ReadInt32();
        if (Flags.IsBitSet(0)) { Broadcasts = true; }
        if (Flags.IsBitSet(1)) { Bots = true; }
        Q = buffer.ReadString();
        Limit = buffer.ReadInt32();
    }
}
