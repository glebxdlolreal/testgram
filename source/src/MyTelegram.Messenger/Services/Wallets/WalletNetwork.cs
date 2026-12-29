using MyTelegram.Schema.Serializer;

namespace MyTelegram.Messenger.Services.Wallets;

// The scope follows the asynchronous RPC, including its authorization and persistence.
internal static class WalletNetwork
{
    private static readonly AsyncLocal<bool> Mainnet = new();
    internal const string Feature = "wallet_mainnet_available";
    internal static bool IsMainnet => Mainnet.Value;
    internal static string CachePrefix => IsMainnet ? "wallet:mainnet" : "wallet";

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
