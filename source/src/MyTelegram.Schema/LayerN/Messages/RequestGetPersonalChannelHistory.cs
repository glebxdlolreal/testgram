// ReSharper disable All

namespace MyTelegram.Schema.Messages.LayerN;

/// <summary>
/// Bots may invoke this method to fetch the message history of the personal channel associated to a user (Layer 225+).
/// <para>See <a href="https://corefork.telegram.org/method/messages.getPersonalChannelHistory" /></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
[TlObject(0x55fb0996)]
public sealed class RequestGetPersonalChannelHistory : IRequest<MyTelegram.Schema.Messages.IMessages>
{
    public uint ConstructorId => 0x55fb0996;

    public MyTelegram.Schema.IInputUser UserId { get; set; } = null!;

    public int Limit { get; set; }

    public int MaxId { get; set; }

    public int MinId { get; set; }

    public long Hash { get; set; }

    public void ComputeFlag()
    {
    }

    public void Serialize(IBufferWriter<byte> writer)
    {
        ComputeFlag();
        writer.Write(ConstructorId);
        writer.Write(UserId);
        writer.Write(Limit);
        writer.Write(MaxId);
        writer.Write(MinId);
        writer.Write(Hash);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        UserId = buffer.Read<MyTelegram.Schema.IInputUser>();
        Limit = buffer.ReadInt32();
        MaxId = buffer.ReadInt32();
        MinId = buffer.ReadInt32();
        Hash = buffer.ReadInt64();
    }
}
