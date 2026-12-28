namespace MyTelegram.LayerTranscoding.Tests;

public sealed class Layer229Tests
{
    private static readonly TlLayerRegistry Registry = new();
    private static readonly LayerTranscoder Codec = new(Registry, new Id32Mapper(), new SemanticRuleEngine());

    [Fact]
    public void Android_7099_uses_the_final_methods_without_the_preview_passkey()
    {
        var layer = Registry.GetSchema(229);
        Registry.CanonicalLayer.ShouldBe(237);
        layer.ById.ShouldNotContainKey(0x5b1ccb28u);
        layer.FunctionsByName["ephemeral.sendMessage"].ConstructorId.ShouldBe(0xba8d5f35u);
        layer.FunctionsByName["ephemeral.editMessage"].ConstructorId.ShouldBe(0xcf9c725bu);
        layer.FunctionsByName["ephemeral.deleteMessage"].ConstructorId.ShouldBe(0x92f6e797u);
        layer.FunctionsByName["ephemeral.getWelcomeMessages"].ConstructorId.ShouldBe(0xdb9ac18du);
        layer.FunctionsByName["ephemeral.deleteWelcomeMessage"].ConstructorId.ShouldBe(0xe882a9e1u);
        layer.FunctionsByName["ephemeral.deleteAllWelcomeMessages"].ConstructorId.ShouldBe(0x734f9721u);
        layer.FunctionsByName["auth.finishFirebasePnvLogin"].ConstructorId.ShouldBe(0x2c85094cu);
        layer.FunctionsByName["auth.firebasePnvSignUp"].ConstructorId.ShouldBe(0x783f6b56u);
        layer.FunctionsByName["messages.forwardMessages"].ParamsByName.ShouldContainKey("from_ephemeral");
        layer.TypesByName["chatAdminRights"].ParamsByName.ShouldContainKey("manage_welcome_messages");
        layer.TypesByName["user"].ParamsByName.ShouldContainKey("linked_community_id");
        var writer = new TlBinaryWriter();
        writer.WriteUInt32(0x777df37a);
        writer.WriteInt32(51);
        writer.WriteString("test");
        var result = Codec.TranscodeRequestToCanonical(writer.ToArray(), 229);
        var init = result.CanonicalBytes!.ToTObject<MyTelegram.Schema.Auth.RequestInitFirebasePnvLogin>()!;
        init.ApiId.ShouldBe(51);
        init.ApiHash.ShouldBe("test");
        init.ExceptIds.ShouldBeNull();
    }

    [Theory]
    [InlineData(228, 0xc39f5324u, 0, true)]
    [InlineData(229, 0xe9b0c658u, 0, false)]
    [InlineData(229, 0xe9b0c658u, 4, true)]
    public void Resale_visibility_respects_the_client_layer(int layer, uint constructor, int flags, bool showName)
    {
        var writer = new TlBinaryWriter();
        writer.WriteUInt32(0x37148dbb);
        writer.WriteInt32(0);
        writer.WriteUInt32(constructor);
        writer.WriteInt32(flags);
        writer.WriteString("gift-1");
        writer.WriteUInt32(0x7da07ec9);
        var result = Codec.TranscodeRequestToCanonical(writer.ToArray(), layer);
        var form = result.CanonicalBytes!.ToTObject<MyTelegram.Schema.Payments.RequestGetPaymentForm>()!;
        form.Invoice.ShouldBeOfType<TInputInvoiceStarGiftResale>().ShowName.ShouldBe(showName);
    }

    [Fact]
    public void Webview_preserves_query_and_inline_result_and_maps_success_to_bool()
    {
        var writer = new TlBinaryWriter();
        writer.WriteUInt32(0xe41cd11d);
        writer.WriteInt64(9007199254740993);
        writer.WriteRawBytes(new TInputBotInlineResultGame
        {
            Id = "game", ShortName = "check", SendMessage = new TInputBotInlineMessageGame()
        }.ToBytes());
        var result = Codec.TranscodeRequestToCanonical(writer.ToArray(), 229);
        var request = result.CanonicalBytes!.ToTObject<MyTelegram.Schema.Messages.RequestSendWebViewResultMessage>()!;
        request.BotQueryId.ShouldBe("9007199254740993");
        request.Result.ShouldBeOfType<TInputBotInlineResultGame>().ShortName.ShouldBe("check");
        var response = Codec.TranscodeRpcResultToClient(new TWebViewMessageSent().ToBytes(), 229,
            result.ClientMethodName, result.ClientReturnType, result.CanonicalReturnType);
        response.ShouldBe(new TBoolTrue().ToBytes());
    }
}
