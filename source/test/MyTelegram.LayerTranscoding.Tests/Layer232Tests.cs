namespace MyTelegram.LayerTranscoding.Tests;

public sealed class Layer232Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Gift_rpc_flags_and_deposit_payload_round_trip(bool flag)
    {
        var registry = new TlLayerRegistry();
        var codec = new LayerTranscoder(registry, new Id32Mapper(), new SemanticRuleEngine());
        var schema = registry.GetSchema(232);
        schema.FunctionsByName["payments.withdrawStarGift"].ConstructorId.ShouldBe(0xec2030aeu);
        schema.FunctionsByName["payments.depositStarGift"].ConstructorId.ShouldBe(0xc0a2ea9fu);
        var withdraw = new MyTelegram.Schema.Payments.RequestWithdrawStarGift
        {
            KeepOnProfile = flag, Stargift = new TInputSavedStarGiftUser { MsgId = 81 },
            TmpPassword = new byte[] { 0, 0xff, 0x80 }
        }.ToBytes();
        codec.TranscodeRequestToCanonical(withdraw, 232).CanonicalBytes.ShouldBe(withdraw);
        var deposit = new MyTelegram.Schema.Payments.RequestDepositStarGift
        {
            HideSender = flag, Peer = new TInputPeerSelf(), Slug = "Scared-Cat-42"
        }.ToBytes();
        var request = codec.TranscodeRequestToCanonical(deposit, 232);
        request.CanonicalBytes.ShouldBe(deposit);
        var payload = new MyTelegram.Schema.Payments.TStarGiftDepositPayload
        {
            NftAddress = "testnet-address", Payload = new byte[] { 0, 255, 42 }, Amount = 50000000
        }.ToBytes();
        codec.TranscodeRpcResultToClient(payload, 232, request.ClientMethodName,
            request.ClientReturnType, request.CanonicalReturnType).ShouldBe(payload);
    }

    [Fact]
    public void Android_7236_round_trip_preserves_share_theme_flags()
    {
        var registry = new TlLayerRegistry();
        var codec = new LayerTranscoder(registry, new Id32Mapper(), new SemanticRuleEngine());
        var layer = registry.GetSchema(232);
        registry.GetSchema(231).FunctionsByName.ShouldNotContainKey("messages.getShareTheme");
        layer.FunctionsByName["messages.getShareTheme"].ConstructorId.ShouldBe(0x761b1c73u);
        layer.FunctionsByName["bots.checkUsername"].ConstructorId.ShouldBe(0xe3ac4c61u);
        layer.FunctionsByName["bots.checkUsername"].ParamsByName.ShouldContainKey("additional");
        var writer = new TlBinaryWriter();
        writer.WriteUInt32(0x761b1c73);
        writer.WriteUInt32(0x7da07ec9);
        var bytes = writer.ToArray();
        var request = codec.TranscodeRequestToCanonical(bytes, 232);
        request.CanonicalBytes.ShouldBe(bytes);
        var theme = new TShareThemeEmojiBackdrop
        {
            BackdropId = 23, Emojis = [new TReactionCustomEmoji { DocumentId = 9007199254740993 }]
        }.ToBytes();
        codec.TranscodeRpcResultToClient(theme, 232, request.ClientMethodName,
            request.ClientReturnType, request.CanonicalReturnType).ShouldBe(theme);
    }
}
