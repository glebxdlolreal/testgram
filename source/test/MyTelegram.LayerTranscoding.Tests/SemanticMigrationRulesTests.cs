using MyTelegram.Schema.Help;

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
                Settings = new TPeerSettings(),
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

    [Fact]
    public void Layer237_ChannelsJoinChannel_WrapsUpdatesInChatInviteJoinResultOk()
    {
        var canonicalUpdates = new TUpdates
        {
            Date = 1_700_000_000,
            Seq = 1,
            Updates = [],
            Chats = [],
            Users = [],
        };

        var l237 = Registry.GetSchema(237);
        var clientBytes = Transcoder.TranscodeRpcResultToClient(
            canonicalUpdates.ToBytes(),
            237,
            "channels.joinChannel",
            "messages.ChatInviteJoinResult",
            "Updates");

        var r = new TlBinaryReader(clientBytes);
        var result = r.ReadBoxedObject(l237).ShouldBeOfType<TlObject>();
        result.Definition.Name.ShouldBe("messages.chatInviteJoinResultOk");
        r.Remaining.ShouldBe(0);
        result.Fields["updates"].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("updates");
    }

    [Fact]
    public void Layer237_ReplyInlineMarkup_And_KeyboardButton_BidirectionalConversion()
    {
        var canonicalMarkup = new TReplyInlineMarkup
        {
            Rows =
            [
                new TKeyboardButtonRow
                {
                    Buttons =
                    [
                        new TKeyboardButtonUrl { Text = "Open", Url = "https://example.com" },
                        new TKeyboardButtonCallback { Text = "Click", Data = "cb1" },
                    ]
                }
            ]
        };

        var l237 = Registry.GetSchema(237);
        var l237Bytes = Transcoder.TranscodeRpcResultToClient(
            canonicalMarkup.ToBytes(),
            237,
            "test",
            "ReplyMarkup",
            "ReplyMarkup");

        var r237 = new TlBinaryReader(l237Bytes);
        var m237 = r237.ReadBoxedObject(l237).ShouldBeOfType<TlObject>();
        m237.Definition.Name.ShouldBe("replyInlineMarkup");
        r237.Remaining.ShouldBe(0);
        var rows237 = m237.Fields["rows"].ShouldBeOfType<TlVector>();
        rows237.Items.Count.ShouldBe(1);
        var row0 = rows237.Items[0].ShouldBeOfType<TlObject>();
        row0.Definition.Name.ShouldBe("keyboardInlineButtonRow");
        var btns = row0.Fields["buttons"].ShouldBeOfType<TlVector>();
        btns.Items.Count.ShouldBe(2);
        btns.Items[0].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("keyboardInlineButton");
        btns.Items[0].ShouldBeOfType<TlObject>().Fields["type"].ShouldBeOfType<TlObject>().Definition.Name.ShouldBe("inlineButtonTypeUrl");

        // Convert back from Layer 237 -> Canonical Layer 224
        var roundTripped = Transcoder.TranscodeValue(m237, l237, Registry.CanonicalServerSchema, "ReplyMarkup", false, false, "test", "reply_markup")
            .ShouldBeOfType<TlObject>();
        roundTripped.Definition.Name.ShouldBe("replyInlineMarkup");
        var w = new TlBinaryWriter();
        w.WriteValue(roundTripped);
        var back = w.WrittenMemory.ToTObject<IReplyMarkup>().ShouldBeOfType<TReplyInlineMarkup>();
        back.Rows.Count.ShouldBe(1);
        back.Rows[0].Buttons.Count.ShouldBe(2);
        back.Rows[0].Buttons[0].ShouldBeOfType<TKeyboardButtonUrl>().Url.ShouldBe("https://example.com");
        back.Rows[0].Buttons[1].ShouldBeOfType<TKeyboardButtonCallback>().Data.ShouldBe("cb1");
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
    public void AndroidLayer237_LegacyUpdatesGetDifferenceCid_TranscodesRequestAndL237Response()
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

        // Canonical request uses L224 updates.getDifference#19c2f763
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(inRes.CanonicalBytes!).ShouldBe(0x19c2f763u);

        // Build Canonical Layer 224 updates.difference#00f49ca0 containing L224 User, Channel, Message
        var canonicalDiff = new MyTelegram.Schema.Updates.TDifference
        {
            NewMessages =
            [
                new TMessage
                {
                    Id = 42,
                    PeerId = new TPeerChannel { ChannelId = 800_000_000_001L },
                    Date = 1_700_000_010,
                    Message = "hello android 237"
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

        var l237Bytes = Transcoder.TranscodeRpcResultToClient(
            canonicalDiff.ToBytes(),
            237,
            inRes.ClientMethodName,
            inRes.ClientReturnType,
            inRes.CanonicalReturnType);

        var r237 = new TlBinaryReader(l237Bytes);
        var diff237 = r237.ReadBoxedObject(Registry.GetSchema(237)).ShouldBeOfType<TlObject>();
        r237.Remaining.ShouldBe(0);
        diff237.Definition.Name.ShouldBe("updates.difference");
        diff237.Definition.ConstructorId.ShouldBe(0xb78fca40u);

        var msg237 = diff237.Fields["new_messages"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        msg237.Definition.ConstructorId.ShouldBe(0x7600b9d3u);

        var ch237 = diff237.Fields["chats"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        ch237.Definition.ConstructorId.ShouldBe(0x7ad15240u);

        var user237 = diff237.Fields["users"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        user237.Definition.ConstructorId.ShouldBe(0xb1b8cc83u);
    }

    [Fact]
    public void AndroidLayer237_LegacyImportChatInviteCid_UsesLayer237ChatInviteJoinResultReturnType()
    {
        // Android DrKLO at LAYER=237 sends messages.importChatInvite#6c50051c (pre-235 CID)
        // yet deserializes response as L237 messages.ChatInviteJoinResult.
        var wReq = new TlBinaryWriter();
        wReq.WriteUInt32(0x6c50051cu);
        wReq.WriteString("invitehash123");

        var inRes = Transcoder.TranscodeRequestToCanonical(wReq.ToArray(), 237);
        inRes.Success.ShouldBeTrue();
        inRes.SyntheticErrorCode.ShouldBeNull();
        inRes.ClientMethodName.ShouldBe("messages.importChatInvite");
        inRes.ClientReturnType.ShouldBe("messages.ChatInviteJoinResult");

        var canonicalUpdates = new TUpdates
        {
            Updates = [],
            Users = [],
            Chats = [],
            Date = 1_700_000_000,
            Seq = 1
        };

        var outBytes = Transcoder.TranscodeRpcResultToClient(
            canonicalUpdates.ToBytes(),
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
    public void AndroidLayer237_UnimplementedAndUnbundledMethods_ReturnHonestMethodInvalid()
    {
        // 1. Bundled L237 method not in Canonical L224: account.getWebBrowserSettings#56655768
        var w1 = new TlBinaryWriter();
        w1.WriteUInt32(0x56655768u);
        w1.WriteInt64(0L);
        var r1 = Transcoder.TranscodeRequestToCanonical(w1.ToArray(), 237);
        r1.Success.ShouldBeTrue();
        r1.SyntheticErrorCode.ShouldBe(400);
        r1.SyntheticErrorMessage.ShouldBe("METHOD_INVALID");
        r1.ClientMethodName.ShouldBe("account.getWebBrowserSettings");

        // 2. Client-specific L237 method absent from schema bundle: messages.getShareTheme#761b1c73
        var w2 = new TlBinaryWriter();
        w2.WriteUInt32(0x761b1c73u);
        w2.WriteString("slug");
        var r2 = Transcoder.TranscodeRequestToCanonical(w2.ToArray(), 237);
        r2.Success.ShouldBeTrue();
        r2.SyntheticErrorCode.ShouldBe(400);
        r2.SyntheticErrorMessage.ShouldBe("METHOD_INVALID");
    }
}
