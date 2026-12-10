// ReSharper disable All

namespace MyTelegram.Schema.Contacts.LayerN;

/// <summary>
/// Add an existing telegram user as contact (Layer 133-215 constructor, without private note).
/// <para>See <a href="https://corefork.telegram.org/method/contacts.addContact" /></para>
/// </summary>
[TlObject(0xe8f463d0)]
public sealed partial class RequestAddContact : IRequest<MyTelegram.Schema.IUpdates>
{
    public uint ConstructorId => 0xe8f463d0;

    public int Flags { get; set; }

    public bool AddPhonePrivacyException { get; set; }

    public MyTelegram.Schema.IInputUser Id { get; set; } = null!;

    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    public string Phone { get; set; } = string.Empty;

    public void ComputeFlag()
    {
        if (AddPhonePrivacyException) { Flags = Flags.SetBit(0); }
    }

    public void Serialize(IBufferWriter<byte> writer)
    {
        ComputeFlag();
        writer.Write(ConstructorId);
        writer.Write(Flags);
        writer.Write(Id);
        writer.Write(FirstName);
        writer.Write(LastName);
        writer.Write(Phone);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        Flags = buffer.ReadInt32();
        if (Flags.IsBitSet(0)) { AddPhonePrivacyException = true; }
        Id = buffer.Read<MyTelegram.Schema.IInputUser>();
        FirstName = buffer.ReadString();
        LastName = buffer.ReadString();
        Phone = buffer.ReadString();
    }

    public int GetLength()
    {
        return 4 + 4 + Id.GetLength() + FirstName.GetTLLength() + LastName.GetTLLength() + Phone.GetTLLength();
    }
}
