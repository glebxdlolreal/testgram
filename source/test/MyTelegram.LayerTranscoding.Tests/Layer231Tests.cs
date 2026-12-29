namespace MyTelegram.LayerTranscoding.Tests;

public sealed class Layer231Tests
{
    [Fact]
    public void Final_wallet_schema_preserves_layer_specific_constructors()
    {
        var registry = new TlLayerRegistry();
        registry.CanonicalLayer.ShouldBe(237);
        var layer = registry.GetSchema(231);
        layer.FunctionsByName.Keys.Count(x => x.StartsWith("wallet.")).ShouldBe(25);
        layer.FunctionsByName["wallet.sendTransfer"].ConstructorId.ShouldBe(0xd9e5d9e2u);
        layer.FunctionsByName["messages.acceptUrlAuth"].ConstructorId.ShouldBe(0x18dd4e92u);
        layer.TypesByName["walletTransaction"].ConstructorId.ShouldBe(0x952dc143u);
        layer.TypesByName["wallet.nftItem"].ConstructorId.ShouldBe(0x3441fd1cu);
        layer.TypesByName["messageActionGramTransfer"].ConstructorId.ShouldBe(0x9329ea33u);
    }
}
