// ReSharper disable All

namespace MyTelegram.Schema.LayerN;

/// <summary>
/// Phone contact (Layer 133-215 constructor, without private note).
/// <para>See <a href="https://corefork.telegram.org/constructor/inputPhoneContact" /></para>
/// </summary>
[TlObject(0xf392b7f4)]
public sealed partial class TInputPhoneContactLayerN : IInputContact
{
    public uint ConstructorId => 0xf392b7f4;

    public int Flags { get; set; }

    public long ClientId { get; set; }

    public string Phone { get; set; } = string.Empty;

    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    public MyTelegram.Schema.ITextWithEntities? Note { get; set; }

    public void ComputeFlag()
    {
    }

    public void Serialize(IBufferWriter<byte> writer)
    {
        writer.Write(ConstructorId);
        writer.Write(ClientId);
        writer.Write(Phone);
        writer.Write(FirstName);
        writer.Write(LastName);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        Flags = 0;
        ClientId = buffer.ReadInt64();
        Phone = buffer.ReadString();
        FirstName = buffer.ReadString();
        LastName = buffer.ReadString();
        Note = null;
    }

    public int GetLength()
    {
        return 4 + 8 + Phone.GetTLLength() + FirstName.GetTLLength() + LastName.GetTLLength();
    }
}
