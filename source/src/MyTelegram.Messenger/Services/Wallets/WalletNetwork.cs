using System.Buffers.Binary;
using MyTelegram.Schema.Serializer;

namespace MyTelegram.Messenger.Services.Wallets;

// The scope follows the asynchronous RPC, including its authorization and persistence.
internal static class WalletNetwork
{
    private static readonly AsyncLocal<bool> Mainnet = new();
    internal const string Feature = "wallet_mainnet_available";
    internal const string TransportEndpoint = "/testgram/wallet/mainnet/v1";
    private const int MaximumQueryBytes = 256 * 1024;
    internal static bool IsMainnet => Mainnet.Value;
    internal static string CachePrefix => IsMainnet ? "wallet:mainnet" : "wallet";

    internal static bool AllowsRequest(Type type) =>
        typeof(IRequest<IObject>).IsAssignableFrom(type) &&
        !typeof(IHasSubQuery).IsAssignableFrom(type) &&
        (type.Namespace == typeof(Schema.Wallet.RequestGetState).Namespace ||
         type.Namespace == typeof(Schema.Toncenter.RequestGetStreamingUrl).Namespace);

    internal static IObject DecodeQuery(string? payload)
    {
        if (payload is { Length: > 0 and <= ((MaximumQueryBytes + 2) / 3 * 4) })
        {
            var bytes = new byte[payload.Length / 4 * 3];
            if (Convert.TryFromBase64String(payload, bytes, out var count) &&
                count is >= 4 and <= MaximumQueryBytes && count % 4 == 0 &&
                SerializerObjectMappings.TryGetTlObjectType(
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes), out var type) && AllowsRequest(type))
            {
                ReadOnlyMemory<byte> buffer = bytes.AsMemory(0, count);
                try
                {
                    var query = buffer.Read<IObject>();
                    if (buffer.IsEmpty) return query;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                          FormatException or IndexOutOfRangeException or System.IO.InvalidDataException)
                {
                    // The payload contained a truncated or malformed TL request.
                }
            }
        }
        RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        throw new System.Diagnostics.UnreachableException();
    }

    internal static async Task<T> RunMainnet<T>(Func<Task<T>> operation)
    {
        var previous = Mainnet.Value;
        Mainnet.Value = true;
        try { return await operation(); }
        finally { Mainnet.Value = previous; }
    }
}

// testgram.invokeWithWalletNetwork#6edfb126 {X:Type} network:int query:!X = X
[TlObject(Id)]
public sealed class RequestInvokeWithWalletNetwork : IRequest<IObject>, IHasSubQuery
{
    public const uint Id = 0x6edfb126;
    public uint ConstructorId => Id;
    public int Network { get; set; }
    public IObject Query { get; set; } = null!;

    public void Serialize(IBufferWriter<byte> writer)
    {
        writer.Write(Id);
        writer.Write(Network);
        writer.Write(Query);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        Network = buffer.ReadInt32();
        Query = buffer.Read<IObject>();
    }
}
