using MyTelegram.Schema.Messages;

namespace MyTelegram.LayerTranscoding.Tests;

public sealed class AllLayersMatrixTranscodingTests
{
    private static readonly TlLayerRegistry Registry = new();
    private static readonly Id32Mapper Id32 = new();
    private static readonly SemanticRuleEngine Rules = new();
    private static readonly LayerTranscoder Transcoder = new(Registry, Id32, Rules);

    [Fact]
    public void All189Layers_InboundInvokeWithLayer_InitConnection_HelpGetConfig_RoundTrips()
    {
        var canonicalConfigBytes = BuildSampleCanonicalConfig().ToBytes();

        foreach (var layer in Registry.ExactLayers)
        {
            var clientSchema = Registry.GetSchema(layer);
            var reqBytes = BuildClientInvokeGetConfig(clientSchema, layer);

            // 1. Client Layer L -> Canonical Layer 237
            var inbound = Transcoder.TranscodeRequestToCanonical(reqBytes, currentClientLayer: 237);
            inbound.Success.ShouldBeTrue($"Inbound failed for layer {layer}");
            inbound.SyntheticErrorCode.ShouldBeNull($"Unexpected error for layer {layer}: {inbound.SyntheticErrorMessage}");
            inbound.DetectedClientLayer.ShouldBe(layer);
            inbound.ClientMethodName.ShouldBe("help.getConfig");
            inbound.CanonicalBytes.ShouldNotBeNull();

            // Verify canonical bytes parse cleanly under Layer 237
            var canonReader = new TlBinaryReader(inbound.CanonicalBytes);
            var canonObj = canonReader.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
            if (clientSchema.TryGetFunction("initConnection", out _))
            {
                canonObj.Definition.Name.ShouldBe("invokeWithLayer");
                ((TlInt)canonObj.Fields["layer"]).Value.ShouldBe(237);
            }
            else
            {
                // Layers 2..8 predate initConnection; invokeWithLayer is unwrapped directly to inner query
                canonObj.Definition.Name.ShouldBe("help.getConfig");
            }

            canonReader.Remaining.ShouldBe(0, $"Trailing canonical bytes for layer {layer}");

            // 2. Canonical Config (Layer 237) -> Client Layer L
            var clientRespBytes = Transcoder.TranscodeRpcResultToClient(
                canonicalConfigBytes,
                layer,
                inbound.ClientMethodName,
                inbound.ClientReturnType,
                inbound.CanonicalReturnType);

            var clientReader = new TlBinaryReader(clientRespBytes);
            var clientCfg = clientReader.ReadBoxedObject(clientSchema).ShouldBeOfType<TlObject>();
            clientCfg.Definition.Name.ShouldBe("config");
            clientReader.Remaining.ShouldBe(0, $"Trailing config bytes for layer {layer}");
            ((TlInt)clientCfg.Fields["this_dc"]).Value.ShouldBe(1);
            var dcOpts = clientCfg.Fields["dc_options"].ShouldBeOfType<TlVector>();
            dcOpts.Items.Count.ShouldBe(2);
        }
    }

    [Fact]
    public void All189Layers_Dialogs_Users_Channels_Messages_And_Pushes_TranscodeCleanly()
    {
        var canonicalDialogsBytes = BuildSampleCanonicalDialogs().ToBytes();
        var canonicalPushBytes = BuildSampleCanonicalPushWithModernOnlyUpdate().ToBytes();

        foreach (var layer in Registry.ExactLayers)
        {
            var clientSchema = Registry.GetSchema(layer);

            // 1. messages.dialogs (with User, Channel, Message, Dialog)
            var clientDialogsBytes = Transcoder.TranscodeRpcResultToClient(
                canonicalDialogsBytes,
                layer,
                "messages.getDialogs",
                "messages.Dialogs",
                "messages.Dialogs");

            var dlgReader = new TlBinaryReader(clientDialogsBytes);
            var clientDialogs = dlgReader.ReadBoxedObject(clientSchema).ShouldBeOfType<TlObject>();
            clientDialogs.Definition.Name.ShouldBe("messages.dialogs");
            dlgReader.Remaining.ShouldBe(0, $"Trailing dialogs bytes for layer {layer}");

            var usersVec = clientDialogs.Fields["users"].ShouldBeOfType<TlVector>();
            usersVec.Items.Count.ShouldBe(2);
            var msgsVec = clientDialogs.Fields["messages"].ShouldBeOfType<TlVector>();
            msgsVec.Items.Count.ShouldBe(1);
            var msgObj = msgsVec.Items[0].ShouldBeOfType<TlObject>();
            ((TlString)msgObj.Fields["message"]).Value.ShouldBe("Hello cross-layer!");

            // 2. Push Updates (with updateNewMessage + modern-only updateStarsBalance)
            var clientPushBytes = Transcoder.TranscodePushToClient(canonicalPushBytes, layer);
            var pushReader = new TlBinaryReader(clientPushBytes);
            var clientPush = pushReader.ReadBoxedObject(clientSchema).ShouldBeOfType<TlObject>();
            clientPush.Definition.Name.ShouldBe("updates");
            pushReader.Remaining.ShouldBe(0, $"Trailing push bytes for layer {layer}");

            var updatesVec = clientPush.Fields["updates"].ShouldBeOfType<TlVector>();
            // updateNewMessage exists in every layer 2..237; updateStarsBalance only exists in newer layers
            updatesVec.Items.Count.ShouldBeGreaterThanOrEqualTo(1);
            var hasStarsBalanceInTarget = clientSchema.TryGetType("updateStarsBalance", out _);
            updatesVec.Items.Count.ShouldBe(hasStarsBalanceInTarget ? 2 : 1, $"Unknown update filtering mismatch on layer {layer}");
        }
    }

    [Fact]
    public void All189Layers_InboundMessagesGetHistory_SendMessage_UploadGetFile_TranscodeCleanly()
    {
        foreach (var layer in Registry.ExactLayers)
        {
            var schema = Registry.GetSchema(layer);

            // messages.sendMessage
            var sendDef = schema.FunctionsByName["messages.sendMessage"];
            var sendObj = BuildSampleRequest(schema, sendDef, new Dictionary<string, TlValue>
            {
                ["peer"] = BuildPeer(schema, 2_000_005),
                ["message"] = new TlString($"msg from L{layer}"),
                ["random_id"] = new TlLong(123456789L + layer),
            });
            var sendBytes = Serialize(sendObj);
            var sendIn = Transcoder.TranscodeRequestToCanonical(sendBytes, layer);
            sendIn.Success.ShouldBeTrue($"sendMessage failed on layer {layer}");
            sendIn.SyntheticErrorCode.ShouldBeNull();
            var cr = new TlBinaryReader(sendIn.CanonicalBytes!);
            var cSend = cr.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
            cSend.Definition.Name.ShouldBe("messages.sendMessage");
            ((TlString)cSend.Fields["message"]).Value.ShouldBe($"msg from L{layer}");
            cr.Remaining.ShouldBe(0);

            // messages.getHistory
            var histDef = schema.FunctionsByName["messages.getHistory"];
            var histObj = BuildSampleRequest(schema, histDef, new Dictionary<string, TlValue>
            {
                ["peer"] = BuildPeer(schema, 2_000_005),
                ["limit"] = new TlInt(20),
            });
            var histIn = Transcoder.TranscodeRequestToCanonical(Serialize(histObj), layer);
            histIn.Success.ShouldBeTrue($"getHistory failed on layer {layer}");
            histIn.SyntheticErrorCode.ShouldBeNull();
            var hr = new TlBinaryReader(histIn.CanonicalBytes!);
            var cHist = hr.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
            cHist.Definition.Name.ShouldBe("messages.getHistory");
            ((TlInt)cHist.Fields["limit"]).Value.ShouldBe(20);
            hr.Remaining.ShouldBe(0);

            // upload.getFile
            var getFileDef = schema.FunctionsByName["upload.getFile"];
            var gfObj = BuildSampleRequest(schema, getFileDef, new Dictionary<string, TlValue>
            {
                ["offset"] = getFileDef.ParamsByName["offset"].BaseType == "long" ? new TlLong(4096) : new TlInt(4096),
                ["limit"] = new TlInt(65536),
            });
            var gfIn = Transcoder.TranscodeRequestToCanonical(Serialize(gfObj), layer);
            gfIn.Success.ShouldBeTrue($"upload.getFile failed on layer {layer}");
            gfIn.SyntheticErrorCode.ShouldBeNull();
            var gr = new TlBinaryReader(gfIn.CanonicalBytes!);
            var cGf = gr.ReadBoxedObject(Registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
            cGf.Definition.Name.ShouldBe("upload.getFile");
            ((TlLong)cGf.Fields["offset"]).Value.ShouldBe(4096L);
            gr.Remaining.ShouldBe(0);
        }
    }

    private static byte[] BuildClientInvokeGetConfig(TlLayerSchema schema, int layer)
    {
        var getCfg = new TlObject(schema.FunctionsByName["help.getConfig"], new Dictionary<string, TlValue>());
        TlObject query = getCfg;

        if (schema.TryGetFunction("initConnection", out var initDef))
        {
            var f = new Dictionary<string, TlValue>
            {
                ["api_id"] = new TlInt(2040),
                ["device_model"] = new TlString("TestDevice"),
                ["system_version"] = new TlString("Linux"),
                ["app_version"] = new TlString("1.0.0"),
                ["system_lang_code"] = new TlString("en"),
                ["lang_pack"] = new TlString("tdesktop"),
                ["lang_code"] = new TlString("en"),
                ["query"] = getCfg,
            };
            query = BuildSampleRequest(schema, initDef, f, genericQuery: getCfg);
        }

        TlObject outer;
        if (schema.TryGetFunction("invokeWithLayer", out var invDef))
        {
            outer = new TlObject(invDef, new Dictionary<string, TlValue>
            {
                ["layer"] = new TlInt(layer),
                ["query"] = query,
            }, genericQuery: query);
        }
        else
        {
            var legacyName = $"invokeWithLayer{layer}";
            if (!schema.TryGetFunction(legacyName, out var legDef))
            {
                // Layer 4 has no dedicated invokeWithLayer4 in schema; use generic invokeWithLayer
                var genericInv = Registry.GetSchema(237).FunctionsByName["invokeWithLayer"];
                outer = new TlObject(genericInv, new Dictionary<string, TlValue>
                {
                    ["layer"] = new TlInt(layer),
                    ["query"] = query,
                }, genericQuery: query);
            }
            else
            {
                outer = new TlObject(legDef, new Dictionary<string, TlValue>
                {
                    ["query"] = query,
                }, genericQuery: query);
            }
        }

        return Serialize(outer);
    }

    private static TlObject BuildSampleRequest(
        TlLayerSchema schema,
        TlDefinition def,
        Dictionary<string, TlValue> overrides,
        TlValue? genericQuery = null)
    {
        var fields = new Dictionary<string, TlValue>(StringComparer.Ordinal);
        foreach (var p in def.Params)
        {
            if (p.IsFlagsMask) continue;
            if (p.IsGenericQuery)
            {
                if (genericQuery != null) fields[p.Name] = genericQuery;
                continue;
            }

            if (overrides.TryGetValue(p.Name, out var ov))
            {
                fields[p.Name] = ov;
            }
            else if (!p.IsOptional)
            {
                fields[p.Name] = Rules.BuildDefaultValue(p, schema)!;
            }
        }

        return new TlObject(def, fields, genericQuery);
    }

    private static TlObject BuildPeer(TlLayerSchema schema, long userId)
    {
        var def = schema.TryGetType("inputPeerUser", out var ipu)
            ? ipu
            : schema.TypesByName["inputPeerForeign"];
        return new TlObject(def, new Dictionary<string, TlValue>
        {
            ["user_id"] = def.ParamsByName["user_id"].BaseType == "long" ? new TlLong(userId) : new TlInt(Id32.ToInt32(userId)),
            ["access_hash"] = new TlLong(987654321L),
        });
    }

    private static byte[] Serialize(TlValue val)
    {
        var w = new TlBinaryWriter();
        w.WriteValue(val);
        return w.ToArray();
    }

    private static TConfig BuildSampleCanonicalConfig() => new()
    {
        Date = 1_700_000_000,
        Expires = 1_700_003_600,
        TestMode = false,
        ThisDc = 1,
        DcOptions =
        [
            new TDcOption { Id = 1, IpAddress = "127.0.0.1", Port = 20443 },
            new TDcOption { Id = 2, IpAddress = "127.0.0.1", Port = 20643, MediaOnly = true },
        ],
        DcTxtDomainName = "testgram.local",
        ChatSizeMax = 200,
        MegagroupSizeMax = 200000,
        ForwardedCountMax = 100,
        OnlineUpdatePeriodMs = 210000,
        OfflineBlurTimeoutMs = 5000,
        OfflineIdleTimeoutMs = 30000,
        OnlineCloudTimeoutMs = 300000,
        NotifyCloudDelayMs = 30000,
        NotifyDefaultDelayMs = 1500,
        PushChatPeriodMs = 60000,
        PushChatLimit = 2,
        EditTimeLimit = 172800,
        RevokeTimeLimit = 2147483647,
        RevokePmTimeLimit = 2147483647,
        RatingEDecay = 2419200,
        StickersRecentLimit = 200,
        ChannelsReadMediaPeriod = 604800,
        CallReceiveTimeoutMs = 20000,
        CallRingTimeoutMs = 90000,
        CallConnectTimeoutMs = 30000,
        CallPacketTimeoutMs = 10000,
        MeUrlPrefix = "https://t.me/",
        CaptionLengthMax = 1024,
        MessageLengthMax = 4096,
        WebfileDcId = 2,
    };

    private static TDialogs BuildSampleCanonicalDialogs() => new()
    {
        Dialogs =
        [
            new TDialog
            {
                Peer = new TPeerUser { UserId = 2_000_002 },
                TopMessage = 42,
                ReadInboxMaxId = 41,
                ReadOutboxMaxId = 42,
                UnreadCount = 1,
                UnreadMentionsCount = 0,
                UnreadReactionsCount = 0,
                UnreadPollVotesCount = 0,
                NotifySettings = new TPeerNotifySettings { ShowPreviews = true, Silent = false },
            }
        ],
        Messages =
        [
            new TMessage
            {
                Id = 42,
                Out = true,
                PeerId = new TPeerUser { UserId = 2_000_002 },
                FromId = new TPeerUser { UserId = 2_000_001 },
                Date = 1_700_000_123,
                Message = "Hello cross-layer!",
                ReplyTo = new TMessageReplyHeader { ReplyToMsgId = 10 },
                Entities = [new TMessageEntityBold { Offset = 0, Length = 5 }],
            }
        ],
        Chats =
        [
            new TChannel
            {
                Id = 800_000_000_007,
                AccessHash = 555555555L,
                Title = "Test Channel",
                Date = 1_700_000_000,
                Photo = new TChatPhotoEmpty(),
                RestrictionReason = [],
                StoriesMaxId = new TRecentStory { MaxId = 77 },
            }
        ],
        Users =
        [
            new TUser
            {
                Id = 2_000_001,
                Self = true,
                FirstName = "Alice",
                LastName = "Tester",
                Username = "alice",
                Phone = "79990000001",
                AccessHash = 111111111L,
                Photo = new TUserProfilePhotoEmpty(),
                Status = new TUserStatusRecently(),
                StoriesMaxId = new TRecentStory { MaxId = 12 },
            },
            new TUser
            {
                Id = 600_000_000_001,
                Bot = true,
                BotInfoVersion = 1,
                Contact = true,
                FirstName = "HelperBot",
                Username = "helper_bot",
                AccessHash = 222222222L,
                Photo = new TUserProfilePhotoEmpty(),
                Status = new TUserStatusEmpty(),
            }
        ]
    };

    private static TUpdates BuildSampleCanonicalPushWithModernOnlyUpdate() => new()
    {
        Date = 1_700_000_200,
        Seq = 1,
        Chats = [],
        Users =
        [
            new TUser
            {
                Id = 2_000_002,
                FirstName = "Bob",
                AccessHash = 333333333L,
                Photo = new TUserProfilePhotoEmpty(),
                Status = new TUserStatusEmpty(),
            }
        ],
        Updates =
        [
            new TUpdateNewMessage
            {
                Pts = 10,
                PtsCount = 1,
                Message = new TMessage
                {
                    Id = 99,
                    PeerId = new TPeerUser { UserId = 2_000_002 },
                    FromId = new TPeerUser { UserId = 2_000_002 },
                    Date = 1_700_000_200,
                    Message = "Live push message!",
                }
            },
            new TUpdateStarsBalance
            {
                Balance = new TStarsAmount { Amount = 500, Nanos = 0 }
            }
        ]
    };
}
