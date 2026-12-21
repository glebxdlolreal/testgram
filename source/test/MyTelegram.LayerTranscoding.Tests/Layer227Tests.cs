namespace MyTelegram.LayerTranscoding.Tests;

public sealed class Layer227Tests
{
    private static readonly TlLayerRegistry Registry = new();

    [Theory]
    [InlineData(0x60ed4229U, "account.toggleWebBrowserSettingsException", "Updates")]
    [InlineData(0x7f6a1e22U, "channels.joinChannel", "messages.ChatInviteJoinResult")]
    [InlineData(0xde91436eU, "messages.importChatInvite", "messages.ChatInviteJoinResult")]
    [InlineData(0x2f51c337U, "messages.chatInviteJoinResultWebView", "messages.ChatInviteJoinResult")]
    [InlineData(0x67ed1f68U, "account.confirmBotConnection", "Bool")]
    [InlineData(0x501569cfU, "messages.getRichMessage", "messages.Messages")]
    [InlineData(0x05f58d0fU, "contacts.search", "contacts.Found")]
    [InlineData(0x63ca67aaU, "pageListItemBlocks", "PageListItem")]
    public void Final_constructors_and_results(uint id, string name, string result)
    {
        var schema = Registry.GetSchema(227);
        schema.ById[id].Name.ShouldBe(name);
        schema.ById[id].ReturnType.ShouldBe(result);
        schema.TypesByName.ShouldNotContainKey("pagelistitemblocks.226");
    }

    [Theory]
    [InlineData(0xdacb836aU, "html")]
    [InlineData(0x004b572cU, "markdown")]
    public void Markup_uses_named_files_not_preview_vectors(uint id, string body)
    {
        var type = Registry.GetSchema(227).ById[id];
        type.ParamsByName["files"].RawType.ShouldBe("flags.2?Vector<InputRichFile>");
        type.ParamsByName[body].RawType.ShouldBe("string");
        foreach (var removed in new[] { "photos", "documents", "users" })
            type.ParamsByName.ShouldNotContainKey(removed);
    }

    [Fact]
    public void Rich_live_draft_without_newer_flags_reaches_the_canonical_handler()
    {
        var wire = new TlBinaryWriter();
        wire.WriteUInt32(0x58943ee2); // messages.setTyping
        wire.WriteInt32(0);
        wire.WriteRawBytes(new TInputPeerUser { UserId = 42, AccessHash = 123 }.ToBytes());
        wire.WriteUInt32(0xe2b23b51); // Layer 227 has no flags before random_id
        wire.WriteInt64(123456);
        wire.WriteRawBytes(new TInputRichMessageMarkdown { Markdown = "**draft**" }.ToBytes());

        var codec = new LayerTranscoder(Registry, new Id32Mapper(), new SemanticRuleEngine());
        var result = codec.TranscodeRequestToCanonical(wire.ToArray(), 227);
        result.Success.ShouldBeTrue();
        var request = result.CanonicalBytes.ToTObject<MyTelegram.Schema.Messages.RequestSetTyping>()!;
        var action = request.Action.ShouldBeOfType<TInputSendMessageRichMessageDraftAction>();
        action.RandomId.ShouldBe(123456);
        action.CanStop.ShouldBeFalse();
        action.KeepOnStop.ShouldBeFalse();
        action.RichMessage.ShouldBeOfType<TInputRichMessageMarkdown>().Markdown.ShouldBe("**draft**");
    }

    [Fact]
    public void Embedded_guard_webview_survives_gateway_and_users_are_downgraded()
    {
        var wire = new TlBinaryWriter();
        wire.WriteUInt32(0x2f51c337);
        wire.WriteInt64(23);
        wire.WriteRawBytes(new TWebViewResultUrl { QueryId = 42, Url = "https://guard.example/", SameOrigin = true }.ToBytes());
        wire.WriteRawBytes(new TVector<IUser>(new TUser { Id = 23, Bot = true, BotInfoVersion = 1 }).ToBytes());
        var codec = new LayerTranscoder(Registry, new Id32Mapper(), new SemanticRuleEngine());
        const string type = "messages.ChatInviteJoinResult";
        foreach (var method in new[] { "channels.joinChannel", "messages.importChatInvite" })
        {
            var bytes = codec.TranscodeRpcResultToClient(wire.ToArray(), 227, method, type, type);
            var reader = new TlBinaryReader(bytes);
            var result = reader.ReadBoxedObject(Registry.GetSchema(227)).ShouldBeOfType<TlObject>();
            reader.Remaining.ShouldBe(0);
            var view = result.Fields["webview"].ShouldBeOfType<TlObject>();
            view.Fields["query_id"].ShouldBeOfType<TlLong>().Value.ShouldBe(42);
            view.Fields["url"].ShouldBeOfType<TlString>().Value.ShouldBe("https://guard.example/");
            var user = result.Fields["users"].ShouldBeOfType<TlVector>().Items.Single().ShouldBeOfType<TlObject>();
            user.Definition.ConstructorId.ShouldBe(Registry.GetSchema(227).TypesByName["user"].ConstructorId);
        }
    }

    [Fact]
    public void Rich_message_survives_nested_transcoding()
    {
        var message = new TMessage
        {
            Id = 23, PeerId = new TPeerUser { UserId = 42 }, Date = 123, Message = "",
            RichMessage = new TRichMessage
            {
                Documents = [], Photos = [],
                Blocks = [new TPageBlockHeading1 { Text = new TTextMath { Source = "x^2" } }]
            }
        };
        var codec = new LayerTranscoder(Registry, new Id32Mapper(), new SemanticRuleEngine());
        var bytes = codec.TranscodeRpcResultToClient(message.ToBytes(), 227, "test", "Message", "Message");
        var reader = new TlBinaryReader(bytes);
        var decoded = reader.ReadBoxedObject(Registry.GetSchema(227)).ShouldBeOfType<TlObject>();
        reader.Remaining.ShouldBe(0);
        decoded.Definition.ConstructorId.ShouldBe(0x7600b9d3U);
        var rich = decoded.Fields["rich_message"].ShouldBeOfType<TlObject>();
        rich.Definition.ConstructorId.ShouldBe(0xbaf39d8bU);
        var block = rich.Fields["blocks"].ShouldBeOfType<TlVector>().Items.Single().ShouldBeOfType<TlObject>();
        var math = block.Fields["text"].ShouldBeOfType<TlObject>();
        math.Fields["source"].ShouldBeOfType<TlString>().Value.ShouldBe("x^2");
    }
}
