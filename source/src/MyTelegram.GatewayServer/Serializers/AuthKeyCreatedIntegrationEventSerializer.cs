namespace MyTelegram.GatewayServer.Serializers;

public sealed class AuthKeyCreatedIntegrationEventEventDataSerializer
    : IEventDataSerializer<AuthKeyCreatedIntegrationEvent>, ITransientDependency
{
    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer)
    {
        return Deserialize(buffer);
    }

    public void Serialize(IBufferWriter<byte> writer, AuthKeyCreatedIntegrationEvent data)
    {
        writer.WriteString(data.ConnectionId);
        writer.Write((byte)data.ConnectionType);
        writer.Write(data.ReqMsgId);
        writer.Write(data.Data);
        writer.Write(data.ServerSalt);
        writer.WriteBool(data.IsPermanent);
        writer.Write(data.SetClientDhParamsAnswer);
        writer.Write(data.DcId);
    }

    public AuthKeyCreatedIntegrationEvent Deserialize(ReadOnlyMemory<byte> buffer)
    {
        var connectionId = buffer.ReadString2() ?? string.Empty;
        var connectionType = (ConnectionType)buffer.ReadByte();
        var reqMsgId = buffer.ReadInt64();
        var data = buffer.ReadMemory();
        var serverSalt = buffer.ReadInt64();
        var isPermanent = buffer.ReadBoolean();
        var setClientDhParamsAnswer = buffer.ReadMemory();
        var dcId = buffer.ReadNullableInt32();

        var rentLength = data.Length + setClientDhParamsAnswer.Length;
        var owner = MemoryPool<byte>.Shared.Rent(rentLength);
        var memory = owner.Memory.Slice(0, rentLength);
        var dataMemory = memory.Slice(0, data.Length);
        data.CopyTo(dataMemory);
        data = dataMemory;
        memory = memory.Slice(data.Length);
        var setClientDhParamsAnswerMemory = memory.Slice(0, setClientDhParamsAnswer.Length);
        setClientDhParamsAnswer.CopyTo(setClientDhParamsAnswerMemory);
        setClientDhParamsAnswer = setClientDhParamsAnswerMemory;

        return new AuthKeyCreatedIntegrationEvent(
            connectionId,
            connectionType,
            reqMsgId,
            data,
            serverSalt,
            isPermanent,
            setClientDhParamsAnswer,
            dcId)
        {
            MemoryOwner = owner
        };
    }
}
