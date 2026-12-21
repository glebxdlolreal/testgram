namespace MyTelegram.LayerTranscoding.Tests;

public sealed class Layer225Tests
{
    private static readonly TlLayerRegistry Registry = new();

    [Fact]
    public void Nested_guest_update_preserves_sender_and_ephemeral_reply()
    {
        var update = new TUpdateBotGuestChatQuery
        {
            QueryId = 123, Qts = 4,
            Message = new TMessage
            {
                Id = 5, Date = 100, Message = "hello", PeerId = new TPeerUser { UserId = 2 },
                GuestchatViaFrom = new TPeerUser { UserId = 3 },
                ReplyTo = new TMessageReplyHeader { ReplyToEphemeral = true, ReplyToMsgId = 1 }
            }
        };
        var transcoder = new LayerTranscoder(Registry, new Id32Mapper(), new SemanticRuleEngine());
        var bytes = transcoder.TranscodeRpcResultToClient(update.ToBytes(), 225, "test", "Update", "Update");
        var reader = new TlBinaryReader(bytes);
        var obj = reader.ReadBoxedObject(Registry.GetSchema(225)).ShouldBeOfType<TlObject>();
        reader.Remaining.ShouldBe(0);
        var message = obj.Fields["message"].ShouldBeOfType<TlObject>();
        message.Definition.ConstructorId.ShouldBe(0x95ef6f2bU);
        message.Fields.ShouldContainKey("guestchat_via_from");
        message.Fields["reply_to"].ShouldBeOfType<TlObject>().Fields.ShouldContainKey("reply_to_ephemeral");
    }

    [Fact]
    public void Premium_days_do_not_shift_currency_or_amount_on_older_layers()
    {
        var response = new MyTelegram.Schema.Auth.TSentCodePaymentRequired
        {
            StoreProduct = "premium", PhoneCodeHash = "code", SupportEmailAddress = "test@example.org",
            SupportEmailSubject = "support", PremiumDays = 7, Currency = "USD", Amount = 99
        };
        var purpose = new TInputStorePaymentAuthCode
        {
            PhoneNumber = "123", PhoneCodeHash = "code", PremiumDays = 7, Currency = "USD", Amount = 99
        };
        var transcoder = new LayerTranscoder(Registry, new Id32Mapper(), new SemanticRuleEngine());
        foreach (var layer in new[] { 224, 225, 237 })
        foreach (var (payload, type) in new[] { (response.ToBytes(), "auth.SentCode"), (purpose.ToBytes(), "InputStorePaymentPurpose") })
        {
            var bytes = transcoder.TranscodeRpcResultToClient(payload, layer, "test", type, type);
            var reader = new TlBinaryReader(bytes);
            var obj = reader.ReadBoxedObject(Registry.GetSchema(layer)).ShouldBeOfType<TlObject>();
            reader.Remaining.ShouldBe(0);
            if (layer >= 225) obj.Fields["premium_days"].ShouldBeOfType<TlInt>().Value.ShouldBe(7);
            else obj.Fields.ShouldNotContainKey("premium_days");
            obj.Fields["currency"].ShouldBeOfType<TlString>().Value.ShouldBe("USD");
            obj.Fields["amount"].ShouldBeOfType<TlLong>().Value.ShouldBe(99);
        }
    }

    // Final May 19 schema, not the intermediate messages.* tone methods.
    [Theory]
    [InlineData("stats.pollStats", 0x2999beedU, "votes_graph")]
    [InlineData("updateBotGuestChatQuery", 0xcdd4093dU, "query_id message reference_messages qts")]
    [InlineData("topPeerCategoryBotsGuestChat", 0x6c24f3ddU, "")]
    [InlineData("inputAiComposeToneDefault", 0x1fe9a9bfU, "tone")]
    [InlineData("inputAiComposeToneID", 0x0773c080U, "id access_hash")]
    [InlineData("inputAiComposeToneSlug", 0x1fa01357U, "slug")]
    [InlineData("aiComposeTone", 0xcff63ea9U, "creator id access_hash slug title emoji_id prompt installs_count author_id example_english")]
    [InlineData("aiComposeToneDefault", 0x9bad6414U, "tone emoji_id title")]
    [InlineData("aicompose.tonesNotModified", 0xc1f46103U, "")]
    [InlineData("aicompose.tones", 0x6c9d0efeU, "hash tones users")]
    [InlineData("aiComposeToneExample", 0xf1d628ecU, "from to")]
    [InlineData("updateAiComposeTones", 0x8c0f91fbU, "")]
    [InlineData("webPageAttributeAiComposeTone", 0x7781fe18U, "emoji_id")]
    [InlineData("bots.accessSettings", 0xdd1fbf93U, "restricted add_users")]
    [InlineData("stats.getPollStats", 0xc27dfa68U, "dark peer msg_id")]
    [InlineData("messages.setBotGuestChatResult", 0xb8f106e3U, "query_id result")]
    [InlineData("aicompose.createTone", 0x4aa83913U, "display_author emoji_id title prompt")]
    [InlineData("aicompose.updateTone", 0x903bcf59U, "tone display_author emoji_id title prompt")]
    [InlineData("aicompose.saveTone", 0x1782cbb1U, "tone unsave")]
    [InlineData("aicompose.deleteTone", 0xdd39316aU, "tone")]
    [InlineData("aicompose.getTone", 0xb2e8ba03U, "tone")]
    [InlineData("aicompose.getTones", 0xabd59201U, "hash")]
    [InlineData("aicompose.getToneExample", 0xd1b4ab14U, "tone num")]
    [InlineData("bots.getAccessSettings", 0x213853a3U, "bot")]
    [InlineData("bots.editAccessSettings", 0x31813cd8U, "restricted bot add_users")]
    [InlineData("messages.deleteParticipantReactions", 0xa0b80cf8U, "peer participant")]
    [InlineData("messages.deleteParticipantReaction", 0xe3b7f82cU, "peer msg_id participant")]
    [InlineData("messages.getPersonalChannelHistory", 0x55fb0996U, "user_id limit max_id min_id hash")]
    public void Added(string name, uint id, string fields)
    {
        Registry.GetSchema(224).ById.ContainsKey(id).ShouldBeFalse();
        foreach (var layer in new[] { 225, 237 })
        {
            var definition = Registry.GetSchema(layer).ById[id];
            definition.Name.ShouldBe(name);
            string.Join(" ", definition.Params.Where(p => !p.IsFlagsMask).Select(p => p.Name)).ShouldBe(fields);
        }
    }

    [Theory]
    [InlineData("message", 0x95ef6f2bU, "guestchat_via_from", "flags2.19?Peer")]
    [InlineData("user", 0x31774388U, "bot_guestchat", "flags2.19?true")]
    [InlineData("poll", 0x966e2dbfU, "subscribers_only", "flags.11?true")]
    [InlineData("poll", 0x966e2dbfU, "countries_iso2", "flags.12?Vector<string>")]
    [InlineData("pollResults", 0xba7bb15eU, "can_view_stats", "flags.7?true")]
    [InlineData("chatBannedRights", 0x9f120418U, "send_reactions", "flags.27?true")]
    [InlineData("messageReplyHeader", 0x1b97dd66U, "reply_to_ephemeral", "flags.13?true")]
    [InlineData("auth.sentCodePaymentRequired", 0xf8827ebfU, "premium_days", "int")]
    [InlineData("inputStorePaymentAuthCode", 0x3fc18057U, "premium_days", "int")]
    [InlineData("contacts.getTopPeers", 0x973478b6U, "bots_guestchat", "flags.17?true")]
    [InlineData("messages.composeMessageWithAI", 0xdaecc589U, "tone", "flags.2?InputAiComposeTone")]
    public void Changed(string name, uint id, string field, string type)
    {
        var definition = Registry.GetSchema(225).ById[id];
        definition.Name.ShouldBe(name);
        definition.ParamsByName[field].RawType.ShouldBe(type);
        foreach (var layer in new[] { 224, 237 })
        {
            var schema = Registry.GetSchema(layer);
            var other = (definition.IsFunction ? schema.FunctionsByName : schema.TypesByName)[name];
            other.ParamsByName.ContainsKey(field).ShouldBe(layer == 237);
        }
        Registry.GetSchema(225).ById[0xfcdad815].ParamsByName["peer"].RawType.ShouldBe("Peer");
    }
}
