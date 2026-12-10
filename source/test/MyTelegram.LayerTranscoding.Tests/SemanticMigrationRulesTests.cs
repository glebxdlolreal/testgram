using System.Text;
using MyTelegram.Schema.Help;
using MyTelegram.Schema.Messages;

namespace MyTelegram.LayerTranscoding.Tests;

public sealed class SemanticMigrationRulesTests
{
    private static readonly TlLayerRegistry Registry = new();
    private static readonly Id32Mapper Id32 = new();
    private static readonly SemanticRuleEngine Rules = new();
    private static readonly LayerTranscoder Transcoder = new(Registry, Id32, Rules);

    [Theory]
    [InlineData(777000L)]
    [InlineData(2_000_042L)]
    [InlineData(1_271_266_957L)]
    [InlineData(1_474_613_229L)]
    [InlineData(600_000_000_000L)]
    [InlineData(600_000_000_123L)]
    [InlineData(600_900_000_001L)]
    [InlineData(700_000_000_005L)]
    [InlineData(800_000_000_099L)]
    [InlineData(9_123_456_789_012L)]
    public void Id32Mapper_RoundTripsAllTestgramIdBandsWithoutCollision(long original64)
    {
        var projected32 = Id32.ToInt32(original64);
        projected32.ShouldBeGreaterThan(0);
        var restored64 = Id32.ToInt64(projected32);
        restored64.ShouldBe(original64);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(71)]
    [InlineData(108)]
    [InlineData(132)]
    [InlineData(133)]
    public void UsersGetFullUser_UnwrapsUsersUserFull_ToLegacyUserFull(int legacyLayer)
    {
        var canonicalResponse = new MyTelegram.Schema.Users.TUserFull
        {
            FullUser = new TUserFull
            {
                Id = 2_000_005,
                About = "Bio text",
                Settings = new MyTelegram.Schema.TPeerSettings(),
                NotifySettings = new TPeerNotifySettings(),
                CommonChatsCount = 3,
                Blocked = true,
            },
            Chats = [],
            Users =
            [
                new TUser
                {
                    Id = 2_000_005,
                    FirstName = "Charlie",
                    LastName = "Legacy",
                    AccessHash = 77777L,
                    Photo = new TUserProfilePhotoEmpty(),
                    Status = new TUserStatusEmpty(),
                }
            ]
        };

        var legacySchema = Registry.GetSchema(legacyLayer);
        var clientBytes = Transcoder.TranscodeRpcResultToClient(
            canonicalResponse.ToBytes(),
            legacyLayer,
            "users.getFullUser",
            "UserFull",
            "users.UserFull");

        var r = new TlBinaryReader(clientBytes);
        var obj = r.ReadBoxedObject(legacySchema).ShouldBeOfType<TlObject>();
        obj.Definition.Name.ShouldBe("userFull");
        r.Remaining.ShouldBe(0);
        obj.Fields.ShouldContainKey("user");
        var embeddedUser = obj.Fields["user"].ShouldBeOfType<TlObject>();
        ((TlString)embeddedUser.Fields["first_name"]).Value.ShouldBe("Charlie");
    }

    [Theory]
    [InlineData(108)]
    [InlineData(133)]
    [InlineData(143)]
    public void HelpGetAppConfig_UnwrapsAppConfig_ToRawJsonValueOnLegacyLayers(int legacyLayer)
    {
        var canonicalResponse = new TAppConfig
        {
            Hash = 42,
            Config = new TJsonObject
            {
                Value =
                [
                    new TJsonObjectValue { Key = "test_key", Value = new TJsonString { Value = "ok" } }
                ]
            }
        };

        var legacySchema = Registry.GetSchema(legacyLayer);
        var clientBytes = Transcoder.TranscodeRpcResultToClient(
            canonicalResponse.ToBytes(),
            legacyLayer,
            "help.getAppConfig",
            "JSONValue",
            "help.AppConfig");

        var r = new TlBinaryReader(clientBytes);
        var jsonObj = r.ReadBoxedObject(legacySchema).ShouldBeOfType<TlObject>();
        jsonObj.Definition.Name.ShouldBe("jsonObject");
        r.Remaining.ShouldBe(0);
        var vec = jsonObj.Fields["value"].ShouldBeOfType<TlVector>();
        vec.Items.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(200, "channels.joinChannel")]
    [InlineData(224, "channels.joinChannel")]
    [InlineData(224, "messages.importChatInvite")]
    public void CanonicalLayer237_ChatInviteJoinResultOk_UnwrapsToUpdates_OnLegacyLayers(int clientLayer, string methodName)
    {
        var canonicalJoinResult = new TChatInviteJoinResultOk
        {
            Updates = new TUpdates
            {
                Date = 1_700_000_000,
                Seq = 1,
                Updates = [],
                Chats = [],
                Users = [],
            }
        };

        var clientSchema = Registry.GetSchema(clientLayer);
        var clientBytes = Transcoder.TranscodeRpcResultToClient(
            canonicalJoinResult.ToBytes(),
            clientLayer,
            methodName,
            "Updates",
            "messages.ChatInviteJoinResult");

        var r = new TlBinaryReader(clientBytes);
        var result = r.ReadBoxedObject(clientSchema).ShouldBeOfType<TlObject>();
        result.Definition.Name.ShouldBe("updates");
        r.Remaining.ShouldBe(0);
        ((TlInt)result.Fields["date"]).Value.ShouldBe(1_700_000_000);
    }

    [Fact]
    public void Layer234_ChannelsJoinChannel_PreservesChatInviteJoinResultOk_WithoutDoubleWrapping()
    {
        var canonicalJoinResult = new TChatInviteJoinResultOk
        {
            Updates = new TUpdates
            {
                Date = 1_700_000_123,
                Seq = 2,
                Updates = [],
                Chats = [],
                Users = [],
            }
        };

        var l234 = Registry.GetSchema(234);
        var clientBytes = Transcoder.TranscodeRpcResultToClient(
            canonicalJoinResult.ToBytes(),
            234,
            "channels.joinChannel",
            "messages.ChatInviteJoinResult",
            "messages.ChatInviteJoinResult");

        var r = new TlBinaryReader(clientBytes);
        var result = r.ReadBoxedObject(l234).ShouldBeOfType<TlObject>();
        result.Definition.Name.ShouldBe("messages.chatInviteJoinResultOk");
        r.Remaining.ShouldBe(0);
        var innerUpdates = result.Fields["updates"].ShouldBeOfType<TlObject>();
        innerUpdates.Definition.Name.ShouldBe("updates");
        ((TlInt)innerUpdates.Fields["date"]).Value.ShouldBe(1_700_000_123);
    }

    [Fact]
    public void CanonicalLayer237_ReplyInlineMarkup_And_KeyboardButton_BidirectionalConversion()
    {
        var canonicalInlineMarkup = new TReplyInlineMarkup
        {
            Rows =
            [
                new TKeyboardInlineButtonRow
                {
                    Buttons =
                    [
                        new TKeyboardInlineButton { Text = "Open", Type = new TInlineButtonTypeUrl { Url = "https://example.com" } },
                        new TKeyboardInlineButton { Text = "Click", Type = new TInlineButtonTypeCallback { Data = Encoding.UTF8.GetBytes("cb1") } },
                        new TKeyboardInlineButton { Text = "Off", Type = new TInlineButtonTypeDisabled() },
                    ]
                }
            ]
        };

        // 1. Canonical L237 -> Client L224 (legacy replyInlineMarkup#48a30254 + keyboardButtonRow + specialized buttons)
        var l224 = Registry.GetSchema(224);
        var l224Bytes = Transcoder.TranscodeRpcResultToClient(
            canonicalInlineMarkup.ToBytes(),
            224,
            "test",
            "ReplyMarkup",
            "ReplyMarkup");

        var r224 = new TlBinaryReader(l224Bytes);
        var m224 = r224.ReadBoxedObject(l224).ShouldBeOfType<TlObject>();
        m224.Definition.Name.ShouldBe("replyInlineMarkup");
        m224.Definition.ConstructorId.ShouldBe(0x48a30254u);
        r224.Remaining.ShouldBe(0);
        var rows224 = m224.Fields["rows"].ShouldBeOfType<TlVector>();
        rows224.Items.Count.ShouldBe(1);
        var row0 = rows224.Items[0].ShouldBeOfType<TlObject>();
        row0.Definition.Name.ShouldBe("keyboardButtonRow");
        var btns = row0.Fields["buttons"].ShouldBeOfType<TlVector>();
        btns.Items.Count.ShouldBe(3);

        var btn0 = btns.Items[0].ShouldBeOfType<TlObject>();
        btn0.Definition.Name.ShouldBe("keyboardButtonUrl");
        ((TlString)btn0.Fields["text"]).Value.ShouldBe("Open");
        ((TlString)btn0.Fields["url"]).Value.ShouldBe("https://example.com");

        var btn1 = btns.Items[1].ShouldBeOfType<TlObject>();
        btn1.Definition.Name.ShouldBe("keyboardButtonCallback");
        ((TlString)btn1.Fields["text"]).Value.ShouldBe("Click");
        Encoding.UTF8.GetString(((TlBytes)btn1.Fields["data"]).Value).ShouldBe("cb1");

        // inlineButtonTypeDisabled degrades gracefully to empty-data keyboardButtonCallback on L<=228
        var btn2 = btns.Items[2].ShouldBeOfType<TlObject>();
        btn2.Definition.Name.ShouldBe("keyboardButtonCallback");
        ((TlString)btn2.Fields["text"]).Value.ShouldBe("Off");
        ((TlBytes)btn2.Fields["data"]).Value.Length.ShouldBe(0);

        // 2. Canonical L237 -> Client L234 preserves keyboardInlineButtonRow + inlineButtonTypeDisabled
        var l234 = Registry.GetSchema(234);
        var l234Bytes = Transcoder.TranscodeRpcResultToClient(
            canonicalInlineMarkup.ToBytes(),
            234,
            "test",
            "ReplyMarkup",
            "ReplyMarkup");
        var r234 = new TlBinaryReader(l234Bytes);
        var m234 = r234.ReadBoxedObject(l234).ShouldBeOfType<TlObject>();
        r234.Remaining.ShouldBe(0);
        var row234 = m234.Fields["rows"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        row234.Definition.Name.ShouldBe("keyboardInlineButtonRow");
        var btns234 = row234.Fields["buttons"].ShouldBeOfType<TlVector>();
        btns234.Items[2].ShouldBeOfType<TlObject>().Fields["type"].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("inlineButtonTypeDisabled");

        // 3. Round-trip back from Client L224 -> Canonical L237
        var roundTripped = Transcoder.TranscodeValue(m224, l224, Registry.CanonicalServerSchema, "ReplyMarkup", false, false, "test", "reply_markup")
            .ShouldBeOfType<TlObject>();
        roundTripped.Definition.Name.ShouldBe("replyInlineMarkup");
        roundTripped.Definition.ConstructorId.ShouldBe(0xb2b15770u);
        var w = new TlBinaryWriter();
        w.WriteValue(roundTripped);
        var back = w.WrittenMemory.ToTObject<IReplyMarkup>().ShouldBeOfType<TReplyInlineMarkup>();
        back.Rows.Count.ShouldBe(1);
        back.Rows[0].Buttons.Count.ShouldBe(3);
        back.Rows[0].Buttons[0].Text.ShouldBe("Open");
        back.Rows[0].Buttons[0].Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://example.com");
        back.Rows[0].Buttons[1].Text.ShouldBe("Click");
        Encoding.UTF8.GetString(back.Rows[0].Buttons[1].Type.ShouldBeOfType<TInlineButtonTypeCallback>().Data.Span).ShouldBe("cb1");

        // 4. Reply keyboard buttons (L237 unified ButtonType <-> L224 legacy KeyboardButton* AND L234 preserved)
        var canonicalReplyKb = new TReplyKeyboardMarkup
        {
            Resize = true,
            Rows =
            [
                new TKeyboardButtonRow
                {
                    Buttons =
                    [
                        new TKeyboardButton { Text = "Plain", Type = new TButtonTypeDefault() },
                        new TKeyboardButton { Text = "Share Phone", Type = new TButtonTypeRequestPhone() },
                        new TKeyboardButton { Text = "Quiz", Type = new TButtonTypeRequestPoll { Quiz = true } },
                    ]
                }
            ]
        };

        var kb224Bytes = Transcoder.TranscodeRpcResultToClient(canonicalReplyKb.ToBytes(), 224, "test", "ReplyMarkup", "ReplyMarkup");
        var rKb224 = new TlBinaryReader(kb224Bytes);
        var kb224 = rKb224.ReadBoxedObject(l224).ShouldBeOfType<TlObject>();
        rKb224.Remaining.ShouldBe(0);
        var kbBtns224 = kb224.Fields["rows"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>().Fields["buttons"].ShouldBeOfType<TlVector>();
        kbBtns224.Items[0].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("keyboardButton");
        kbBtns224.Items[1].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("keyboardButtonRequestPhone");
        kbBtns224.Items[2].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("keyboardButtonRequestPoll");

        // L237 -> L234 must preserve buttonTypeRequestPhone (not overwrite with buttonTypeDefault!)
        var kb234Bytes = Transcoder.TranscodeRpcResultToClient(canonicalReplyKb.ToBytes(), 234, "test", "ReplyMarkup", "ReplyMarkup");
        var rKb234 = new TlBinaryReader(kb234Bytes);
        var kb234 = rKb234.ReadBoxedObject(l234).ShouldBeOfType<TlObject>();
        rKb234.Remaining.ShouldBe(0);
        var kbBtns234 = kb234.Fields["rows"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>().Fields["buttons"].ShouldBeOfType<TlVector>();
        kbBtns234.Items[1].ShouldBeOfType<TlObject>().Fields["type"].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("buttonTypeRequestPhone");

        // Round-trip L224 reply keyboard -> Canonical L237
        var kbBackObj = Transcoder.TranscodeValue(kb224, l224, Registry.CanonicalServerSchema, "ReplyMarkup", false, false, "test", "reply_markup")
            .ShouldBeOfType<TlObject>();
        var wKb = new TlBinaryWriter();
        wKb.WriteValue(kbBackObj);
        var kbBack = wKb.WrittenMemory.ToTObject<IReplyMarkup>().ShouldBeOfType<TReplyKeyboardMarkup>();
        kbBack.Rows[0].Buttons[0].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeDefault>();
        kbBack.Rows[0].Buttons[1].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPhone>();
        kbBack.Rows[0].Buttons[2].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPoll>().Quiz.ShouldBe(true);
    }

    [Fact]
    public void CanonicalLayer237_BotVerification_And_SetCustomVerification_TextWithEntitiesBidirectional()
    {
        var l224 = Registry.GetSchema(224);

        // 1. Canonical L237 TBotVerification (TextWithEntities) -> Client L224 (string) -> back to L237
        var canonicalBv = new TBotVerification
        {
            BotId = 600_000_000_001L,
            Icon = 999L,
            Description = new TTextWithEntities { Text = "Verified organization", Entities = [] }
        };
        var bv224Bytes = Transcoder.TranscodeRpcResultToClient(canonicalBv.ToBytes(), 224, "test", "BotVerification", "BotVerification");
        var rBv = new TlBinaryReader(bv224Bytes);
        var bv224 = rBv.ReadBoxedObject(l224).ShouldBeOfType<TlObject>();
        rBv.Remaining.ShouldBe(0);
        bv224.Definition.ConstructorId.ShouldBe(0xf93cd45cu);
        ((TlString)bv224.Fields["description"]).Value.ShouldBe("Verified organization");

        var bvBackObj = Transcoder.TranscodeValue(bv224, l224, Registry.CanonicalServerSchema, "BotVerification", false, false, "test", "bot_verification")
            .ShouldBeOfType<TlObject>();
        var wBv = new TlBinaryWriter();
        wBv.WriteValue(bvBackObj);
        var bvBack = wBv.WrittenMemory.ToTObject<IBotVerification>().ShouldBeOfType<TBotVerification>();
        bvBack.Description.Text.ShouldBe("Verified organization");

        // 2. Canonical L237 TBotVerifierSettings (TextWithEntities) -> Client L224 (string)
        var canonicalSettings = new TBotVerifierSettings
        {
            CanModifyCustomDescription = true,
            Icon = 123L,
            Company = "Acme",
            CustomDescription = new TTextWithEntities { Text = "Trusted partner", Entities = [] }
        };
        var vs224Bytes = Transcoder.TranscodeRpcResultToClient(canonicalSettings.ToBytes(), 224, "test", "BotVerifierSettings", "BotVerifierSettings");
        var rVs = new TlBinaryReader(vs224Bytes);
        var vs224 = rVs.ReadBoxedObject(l224).ShouldBeOfType<TlObject>();
        rVs.Remaining.ShouldBe(0);
        vs224.Definition.ConstructorId.ShouldBe(0xb0cd6617u);
        ((TlString)vs224.Fields["custom_description"]).Value.ShouldBe("Trusted partner");

        // 3. Client L224 bots.setCustomVerification(custom_description: string) -> Canonical L237 (TextWithEntities)
        var setVerifDef224 = l224.FunctionsByName["bots.setCustomVerification"];
        var req224 = new TlObject(setVerifDef224, new Dictionary<string, TlValue>
        {
            ["enabled"] = TlBool.True,
            ["peer"] = new TlObject(l224.TypesByName["inputPeerEmpty"], new Dictionary<string, TlValue>()),
            ["custom_description"] = new TlString("Official badge")
        });
        var wReq = new TlBinaryWriter();
        wReq.WriteValue(req224);

        var inRes = Transcoder.TranscodeRequestToCanonical(wReq.ToArray(), 224);
        inRes.Success.ShouldBeTrue();
        inRes.SyntheticErrorCode.ShouldBeNull();
        var rCanon = new TlBinaryReader(inRes.CanonicalBytes!);
        var canonReq = rCanon.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
        rCanon.Remaining.ShouldBe(0);
        canonReq.Definition.ConstructorId.ShouldBe(0xf4946757u);
        var customDesc = canonReq.Fields["custom_description"].ShouldBeOfType<TlObject>();
        customDesc.Definition.Name.ShouldBe("textWithEntities");
        ((TlString)customDesc.Fields["text"]).Value.ShouldBe("Official badge");
    }

    [Fact]
    public void ClientLayer224_MessagesComposeMessageWithAI_MapsChangeToneToInputAiComposeToneDefault()
    {
        var l224 = Registry.GetSchema(224);
        var composeDef = l224.FunctionsByName["messages.composeMessageWithAI"];
        var req224 = new TlObject(composeDef, new Dictionary<string, TlValue>
        {
            ["proofread"] = TlBool.True,
            ["text"] = new TlObject(l224.TypesByName["textWithEntities"], new Dictionary<string, TlValue>
            {
                ["text"] = new TlString("hello world"),
                ["entities"] = new TlVector([], "MessageEntity")
            }),
            ["change_tone"] = new TlString("formal")
        });
        var wReq = new TlBinaryWriter();
        wReq.WriteValue(req224);

        var inRes = Transcoder.TranscodeRequestToCanonical(wReq.ToArray(), 224);
        inRes.Success.ShouldBeTrue();
        inRes.SyntheticErrorCode.ShouldBeNull();
        inRes.CanonicalMethodName.ShouldBe("messages.composeMessageWithAI");

        var r = new TlBinaryReader(inRes.CanonicalBytes!);
        var canonReq = r.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
        r.Remaining.ShouldBe(0);
        canonReq.Definition.ConstructorId.ShouldBe(0xdaecc589u);
        var tone = canonReq.Fields["tone"].ShouldBeOfType<TlObject>();
        tone.Definition.Name.ShouldBe("inputAiComposeToneDefault");
        tone.Definition.ConstructorId.ShouldBe(0x1fe9a9bfu);
        ((TlString)tone.Fields["tone"]).Value.ShouldBe("formal");
    }

    [Fact]
    public void LegacyChannelsGetFutureCreatorAfterLeave_AliasesToMessagesGetFutureChatCreatorAfterLeave()
    {
        var l222 = Registry.GetSchema(222);
        var fn = l222.FunctionsByName["channels.getFutureCreatorAfterLeave"];
        var req = new TlObject(fn, new Dictionary<string, TlValue>
        {
            ["channel"] = new TlObject(l222.TypesByName["inputChannel"], new Dictionary<string, TlValue>
            {
                ["channel_id"] = new TlLong(800_000_000_009L),
                ["access_hash"] = new TlLong(555555L),
            })
        });
        var w = new TlBinaryWriter();
        w.WriteValue(req);

        var res = Transcoder.TranscodeRequestToCanonical(w.ToArray(), 222);
        res.Success.ShouldBeTrue();
        res.SyntheticErrorCode.ShouldBeNull();
        res.CanonicalMethodName.ShouldBe("messages.getFutureChatCreatorAfterLeave");

        var r = new TlBinaryReader(res.CanonicalBytes!);
        var canonReq = r.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
        r.Remaining.ShouldBe(0);
        canonReq.Definition.Name.ShouldBe("messages.getFutureChatCreatorAfterLeave");
        var peer = canonReq.Fields["peer"].ShouldBeOfType<TlObject>();
        peer.Definition.Name.ShouldBe("inputPeerChannel");
        ((TlLong)peer.Fields["channel_id"]).Value.ShouldBe(800_000_000_009L);
    }

    [Fact]
    public void CanonicalLayer237_PageListOrderedItem_DefaultsMissingNumToEmptyString_OnLayer224()
    {
        var l224 = Registry.GetSchema(224);

        var itemBlocks = new TPageListOrderedItemBlocks
        {
            Checkbox = true,
            Num = null,
            Blocks = []
        };
        var blocks224Bytes = Transcoder.TranscodeRpcResultToClient(itemBlocks.ToBytes(), 224, "test", "PageListOrderedItem", "PageListOrderedItem");
        var rb = new TlBinaryReader(blocks224Bytes);
        var ob = rb.ReadBoxedObject(l224).ShouldBeOfType<TlObject>();
        rb.Remaining.ShouldBe(0);
        ob.Definition.ConstructorId.ShouldBe(0x98dd8936u);
        ((TlString)ob.Fields["num"]).Value.ShouldBe(string.Empty);

        var itemText = new TPageListOrderedItemText
        {
            Checkbox = true,
            Num = null,
            Text = new TTextEmpty()
        };
        var text224Bytes = Transcoder.TranscodeRpcResultToClient(itemText.ToBytes(), 224, "test", "PageListOrderedItem", "PageListOrderedItem");
        var rt = new TlBinaryReader(text224Bytes);
        var ot = rt.ReadBoxedObject(l224).ShouldBeOfType<TlObject>();
        rt.Remaining.ShouldBe(0);
        ot.Definition.ConstructorId.ShouldBe(0x5e068047u);
        ((TlString)ot.Fields["num"]).Value.ShouldBe(string.Empty);
    }

    [Fact]
    public void LegacyChannelsGetForumTopics_AliasesToCanonicalMessagesGetForumTopics()
    {
        var l158 = Registry.GetSchema(158);
        var fn = l158.FunctionsByName["channels.getForumTopics"];
        var req = new TlObject(fn, new Dictionary<string, TlValue>
        {
            ["channel"] = new TlObject(l158.TypesByName["inputChannel"], new Dictionary<string, TlValue>
            {
                ["channel_id"] = new TlLong(800_000_000_001L),
                ["access_hash"] = new TlLong(444444L),
            }),
            ["offset_date"] = new TlInt(0),
            ["offset_id"] = new TlInt(0),
            ["offset_topic"] = new TlInt(0),
            ["limit"] = new TlInt(20),
        });
        var w = new TlBinaryWriter();
        w.WriteValue(req);

        var res = Transcoder.TranscodeRequestToCanonical(w.ToArray(), 158);
        res.Success.ShouldBeTrue();
        res.SyntheticErrorCode.ShouldBeNull();
        res.CanonicalMethodName.ShouldBe("messages.getForumTopics");

        var r = new TlBinaryReader(res.CanonicalBytes!);
        var canonicalReq = r.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
        canonicalReq.Definition.Name.ShouldBe("messages.getForumTopics");
        var peer = canonicalReq.Fields["peer"].ShouldBeOfType<TlObject>();
        peer.Definition.Name.ShouldBe("inputPeerChannel");
        ((TlLong)peer.Fields["channel_id"]).Value.ShouldBe(800_000_000_001L);
    }

    [Fact]
    public void LegacyLayer108_Message_ToId_FromIdInt_ReplyToMsgId_RoundTrips()
    {
        var canonicalMsg = new TMessage
        {
            Id = 15,
            Out = true,
            PeerId = new TPeerChannel { ChannelId = 800_000_000_003 },
            FromId = new TPeerUser { UserId = 2_000_010 },
            ReplyTo = new TMessageReplyHeader { ReplyToMsgId = 14 },
            Date = 1_700_000_000,
            Message = "hello L108",
        };

        var l108 = Registry.GetSchema(108);
        var bytes108 = Transcoder.TranscodeRpcResultToClient(canonicalMsg.ToBytes(), 108, "test", "Message", "Message");

        var r = new TlBinaryReader(bytes108);
        var m108 = r.ReadBoxedObject(l108).ShouldBeOfType<TlObject>();
        m108.Definition.Name.ShouldBe("message");
        r.Remaining.ShouldBe(0);
        ((TlInt)m108.Fields["from_id"]).Value.ShouldBe(2_000_010);
        ((TlInt)m108.Fields["reply_to_msg_id"]).Value.ShouldBe(14);
        var toId = m108.Fields["to_id"].ShouldBeOfType<TlObject>();
        toId.Definition.Name.ShouldBe("peerChannel");
        var chId32 = ((TlInt)toId.Fields["channel_id"]).Value;
        Id32.ToInt64(chId32).ShouldBe(800_000_000_003L);
    }

    [Fact]
    public void AndroidLayer237_LegacyUpdatesGetDifferenceCid_TranscodesRequestToCanonical237()
    {
        // Official Telegram Android (DrKLO) at LAYER=237 still sends updates.getDifference#25939651
        // (historical L160..199 CID) while expecting Layer 237 updates.difference#b78fca40 with
        // L237 user#b1b8cc83, channel#7ad15240, and message#7600b9d3.
        var wReq = new TlBinaryWriter();
        wReq.WriteUInt32(0x25939651u); // updates.getDifference (DrKLO Android L237)
        wReq.WriteUInt32(0u);          // flags = 0
        wReq.WriteInt32(10);           // pts
        wReq.WriteInt32(1_700_000_000); // date
        wReq.WriteInt32(0);            // qts

        var inRes = Transcoder.TranscodeRequestToCanonical(wReq.ToArray(), 237);
        inRes.Success.ShouldBeTrue();
        inRes.SyntheticErrorCode.ShouldBeNull();
        inRes.ClientMethodName.ShouldBe("updates.getDifference");
        inRes.ClientReturnType.ShouldBe("updates.Difference");
        inRes.CanonicalMethodName.ShouldBe("updates.getDifference");

        // Canonical request uses L237 updates.getDifference#19c2f763
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(inRes.CanonicalBytes!).ShouldBe(0x19c2f763u);

        // Build Canonical Layer 237 updates.difference#b78fca40 containing L237 User, Channel, Message
        // and verify it transcodes cleanly to L224 client too!
        var canonicalDiff = new MyTelegram.Schema.Updates.TDifference
        {
            NewMessages =
            [
                new TMessage
                {
                    Id = 42,
                    PeerId = new TPeerChannel { ChannelId = 800_000_000_001L },
                    Date = 1_700_000_010,
                    Message = "hello cross-layer diff"
                }
            ],
            NewEncryptedMessages = [],
            OtherUpdates = [],
            Chats =
            [
                new TChannel
                {
                    Id = 800_000_000_001L,
                    Title = "News",
                    Photo = new TChatPhotoEmpty(),
                    Date = 1_700_000_000
                }
            ],
            Users =
            [
                new TUser
                {
                    Id = 2_010_001L,
                    Self = true,
                    FirstName = "Alice"
                }
            ],
            State = new MyTelegram.Schema.Updates.TState { Pts = 11, Qts = 0, Date = 1_700_000_010, Seq = 1, UnreadCount = 0 }
        };

        var l224Bytes = Transcoder.TranscodeRpcResultToClient(
            canonicalDiff.ToBytes(),
            224,
            "updates.getDifference",
            "updates.Difference",
            "updates.Difference");

        var r224 = new TlBinaryReader(l224Bytes);
        var diff224 = r224.ReadBoxedObject(Registry.GetSchema(224)).ShouldBeOfType<TlObject>();
        r224.Remaining.ShouldBe(0);
        diff224.Definition.Name.ShouldBe("updates.difference");
        diff224.Definition.ConstructorId.ShouldBe(0x00f49ca0u);

        var msg224 = diff224.Fields["new_messages"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        msg224.Definition.ConstructorId.ShouldBe(0x3ae56482u);

        var ch224 = diff224.Fields["chats"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        ch224.Definition.ConstructorId.ShouldBe(0x1c32b11cu);

        var user224 = diff224.Fields["users"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        user224.Definition.ConstructorId.ShouldBe(0x31774388u);
    }

    [Fact]
    public void AndroidLayer237_LegacyImportChatInviteCid_TranscodesToLayer237ImportChatInvite()
    {
        // Android DrKLO at LAYER=237 sends messages.importChatInvite#6c50051c (pre-226 CID)
        // yet deserializes response as L237 messages.ChatInviteJoinResult.
        var wReq = new TlBinaryWriter();
        wReq.WriteUInt32(0x6c50051cu);
        wReq.WriteString("invitehash123");

        var inRes = Transcoder.TranscodeRequestToCanonical(wReq.ToArray(), 237);
        inRes.Success.ShouldBeTrue();
        inRes.SyntheticErrorCode.ShouldBeNull();
        inRes.ClientMethodName.ShouldBe("messages.importChatInvite");
        inRes.ClientReturnType.ShouldBe("messages.ChatInviteJoinResult");
        inRes.CanonicalReturnType.ShouldBe("messages.ChatInviteJoinResult");
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(inRes.CanonicalBytes!).ShouldBe(0xde91436eu);

        var canonicalJoinResult = new TChatInviteJoinResultOk
        {
            Updates = new TUpdates
            {
                Updates = [],
                Users = [],
                Chats = [],
                Date = 1_700_000_000,
                Seq = 1
            }
        };

        var outBytes = Transcoder.TranscodeRpcResultToClient(
            canonicalJoinResult.ToBytes(),
            237,
            inRes.ClientMethodName,
            inRes.ClientReturnType,
            inRes.CanonicalReturnType);

        var r = new TlBinaryReader(outBytes);
        var obj = r.ReadBoxedObject(Registry.GetSchema(237)).ShouldBeOfType<TlObject>();
        r.Remaining.ShouldBe(0);
        obj.Definition.Name.ShouldBe("messages.chatInviteJoinResultOk");
    }

    [Fact]
    public void BundledLayer237MethodsSucceed_WhileObsoleteAndUnbundledMethodsReturnMethodInvalid()
    {
        // 1. Bundled L237 method NOW natively supported in Canonical Layer 237: account.getWebBrowserSettings#56655768
        var w1 = new TlBinaryWriter();
        w1.WriteUInt32(0x56655768u);
        w1.WriteInt64(0L);
        var r1 = Transcoder.TranscodeRequestToCanonical(w1.ToArray(), 237);
        r1.Success.ShouldBeTrue();
        r1.SyntheticErrorCode.ShouldBeNull();
        r1.CanonicalMethodName.ShouldBe("account.getWebBrowserSettings");

        // 2. Client-specific L237 method absent from schema bundle: messages.getShareTheme#761b1c73
        var w2 = new TlBinaryWriter();
        w2.WriteUInt32(0x761b1c73u);
        w2.WriteString("slug");
        var r2 = Transcoder.TranscodeRequestToCanonical(w2.ToArray(), 237);
        r2.Success.ShouldBeTrue();
        r2.SyntheticErrorCode.ShouldBe(400);
        r2.SyntheticErrorMessage.ShouldBe("METHOD_INVALID");

        // 3. Obsolete Layer 71 method without a Canonical Layer 237 counterpart: contacts.exportCard#84e53737
        var w3 = new TlBinaryWriter();
        w3.WriteUInt32(0x84e53737u);
        var r3 = Transcoder.TranscodeRequestToCanonical(w3.ToArray(), 71);
        r3.Success.ShouldBeTrue();
        r3.SyntheticErrorCode.ShouldBe(400);
        r3.SyntheticErrorMessage.ShouldBe("METHOD_INVALID");
        r3.ClientMethodName.ShouldBe("contacts.exportCard");
    }

    [Fact]
    public void CanonicalLayer237_CoreEntities_TranscodeBidirectionallyWithLayer224()
    {
        var l224 = Registry.GetSchema(224);
        var l237 = Registry.CanonicalServerSchema;

        var cases = new (IObject Obj, string TlType, uint ExpectedL224Cid)[]
        {
            (new TDialogs { Dialogs = [], Messages = [], Chats = [], Users = [] }, "messages.Dialogs", 0x15ba6c40u),
            (new TDialogsSlice { Count = 5, Dialogs = [], Messages = [], Chats = [], Users = [] }, "messages.Dialogs", 0x71e094f3u),
            (new TPeerDialogs { Dialogs = [], Messages = [], Chats = [], Users = [], State = new MyTelegram.Schema.Updates.TState { Pts = 1, Qts = 0, Date = 100, Seq = 1, UnreadCount = 0 } }, "messages.PeerDialogs", 0x3371c354u),
            (new MyTelegram.Schema.Updates.TDifference { NewMessages = [], NewEncryptedMessages = [], OtherUpdates = [], Chats = [], Users = [], State = new MyTelegram.Schema.Updates.TState { Pts = 1, Qts = 0, Date = 100, Seq = 1, UnreadCount = 0 } }, "updates.Difference", 0x00f49ca0u),
            (new MyTelegram.Schema.Updates.TDifferenceSlice { NewMessages = [], NewEncryptedMessages = [], OtherUpdates = [], Chats = [], Users = [], IntermediateState = new MyTelegram.Schema.Updates.TState { Pts = 1, Qts = 0, Date = 100, Seq = 1, UnreadCount = 0 } }, "updates.Difference", 0xa8fb1981u),
            (new MyTelegram.Schema.Updates.TChannelDifference { Final = true, Pts = 7, NewMessages = [], OtherUpdates = [], Chats = [], Users = [] }, "updates.ChannelDifference", 0x2064674eu),
            (new MyTelegram.Schema.Updates.TChannelDifferenceTooLong { Final = true, Dialog = new TDialog { Peer = new TPeerChannel { ChannelId = 800_000_000_001L }, NotifySettings = new TPeerNotifySettings() }, Messages = [], Chats = [], Users = [] }, "updates.ChannelDifference", 0xa4bcc6feu),
            (new TForumTopics { OrderByCreateDate = true, TopIcons = [100L], Count = 0, Topics = [], Messages = [], Chats = [], Users = [], Pts = 1 }, "messages.ForumTopics", 0x367617d3u),
            (new TPoll { Id = 42L, SubscribersOnly = true, CountriesIso2 = ["US"], Question = new TTextWithEntities { Text = "Q?", Entities = [] }, Answers = [], Hash = 99L }, "Poll", 0xb8425be9u),
            (new TPollResults { HasUnreadVotes = true, CanViewStats = true, TotalVoters = 3 }, "PollResults", 0xba7bb15eu),
            (new TChannel { Id = 800_000_000_001L, Title = "Ch", Photo = new TChatPhotoEmpty(), Date = 100, InNews = true, ForumSidebar = true, LinkedCommunityId = 123L, PinnedMsgId = 5 }, "Chat", 0x1c32b11cu),
            (new TChannelFull { Id = 800_000_000_001L, About = "About", ChatPhoto = new TPhotoEmpty { Id = 0 }, NotifySettings = new TPeerNotifySettings(), BotInfo = [], Pts = 1, HasWelcomeMessages = true, GuardBotId = 600_000_000_001L, BotVerification = new TBotVerification { BotId = 1, Icon = 2, Description = new TTextWithEntities { Text = "Desc", Entities = [] } } }, "ChatFull", 0xe4e0b29du),
            (new TUser { Id = 2_000_001L, FirstName = "Alice", BotGuestchat = true, BotGuard = true, LinkedCommunityId = 123L }, "User", 0x31774388u),
            (new TUserFull { Id = 2_000_001L, Settings = new MyTelegram.Schema.TPeerSettings(), NotifySettings = new TPeerNotifySettings(), CommonChatsCount = 1, BotVerification = new TBotVerification { BotId = 1, Icon = 2, Description = new TTextWithEntities { Text = "UserDesc", Entities = [] } } }, "UserFull", 0x06cbe645u),
            (new TMessage { Id = 7, PeerId = new TPeerUser { UserId = 2_000_001L }, Date = 100, Message = "Hi", FromRank = "Admin" }, "Message", 0x3ae56482u),
            (new TDraftMessage { Message = "Draft", Date = 100 }, "DraftMessage", 0x96eaa5ebu),
        };

        foreach (var (obj, tlType, expectedL224Cid) in cases)
        {
            var l237Bytes = obj.ToBytes();
            var l224Bytes = Transcoder.TranscodeRpcResultToClient(l237Bytes, 224, "test", tlType, tlType);
            var r224 = new TlBinaryReader(l224Bytes);
            var obj224 = r224.ReadBoxedObject(l224).ShouldBeOfType<TlObject>();
            r224.Remaining.ShouldBe(0, $"Trailing L224 bytes for {obj.GetType().Name}");
            obj224.Definition.ConstructorId.ShouldBe(expectedL224Cid, $"Unexpected L224 CID for {obj.GetType().Name}");

            // Round-trip L224 -> Canonical L237
            var backObj = Transcoder.TranscodeValue(obj224, l224, l237, tlType, false, false, "test", "result")
                .ShouldBeOfType<TlObject>();
            var wBack = new TlBinaryWriter();
            wBack.WriteValue(backObj);
            var rBack = new TlBinaryReader(wBack.WrittenSpan);
            var reparsed237 = rBack.ReadBoxedObject(l237).ShouldBeOfType<TlObject>();
            rBack.Remaining.ShouldBe(0, $"Trailing round-trip L237 bytes for {obj.GetType().Name}");
            reparsed237.Definition.ConstructorId.ShouldBe(obj.ConstructorId, $"Unexpected L237 CID after round-trip for {obj.GetType().Name}");
        }
    }
}
