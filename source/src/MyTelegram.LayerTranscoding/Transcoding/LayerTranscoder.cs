using MyTelegram.LayerTranscoding.Codec;
using MyTelegram.LayerTranscoding.Schema;

namespace MyTelegram.LayerTranscoding.Transcoding;

public sealed record InboundTranscodeResult(
    bool Success,
    byte[]? CanonicalBytes,
    int? DetectedClientLayer,
    string? ClientMethodName,
    string? ClientReturnType,
    string? CanonicalMethodName,
    string? CanonicalReturnType,
    int? SyntheticErrorCode = null,
    string? SyntheticErrorMessage = null);

public sealed class LayerTranscoder(
    ITlLayerRegistry registry,
    Id32Mapper id32Mapper,
    SemanticRuleEngine rules)
{
    public ITlLayerRegistry Registry => registry;

    /// <summary>
    /// Transcodes an incoming application-layer request from <paramref name="currentClientLayer"/>
    /// (or a newly discovered layer inside invokeWithLayer*) into Canonical Layer 237 bytes.
    /// </summary>
    public InboundTranscodeResult TranscodeRequestToCanonical(
        ReadOnlySpan<byte> payload,
        int currentClientLayer)
    {
        if (payload.Length < 4)
        {
            return new InboundTranscodeResult(false, null, null, null, null, null, null);
        }

        // Handle gzip_packed transparently at request top-level
        var firstCid = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (firstCid == TlSchemaParser.GzipPackedConstructorId)
        {
            var gzReader = new TlBinaryReader(payload);
            _ = gzReader.ReadUInt32();
            var packed = gzReader.ReadBytes();
            var unpacked = TlBinaryReader.Gunzip(packed);
            return TranscodeRequestToCanonical(unpacked, currentClientLayer);
        }

        // Pre-scan any nested wrapper chain to find invokeWithLayer / invokeWithLayer2..18 before full parsing,
        // because invokeAfterMsg/invokeWithoutUpdates may wrap invokeWithLayer(L, initConnection(...)).
        var detectedLayer = DetectLayerInWrapperChain(payload);
        if (detectedLayer.HasValue && !registry.IsValidLayer(detectedLayer.Value))
        {
            return new InboundTranscodeResult(
                Success: true,
                CanonicalBytes: null,
                DetectedClientLayer: detectedLayer.Value,
                ClientMethodName: "invokeWithLayer",
                ClientReturnType: "Object",
                CanonicalMethodName: null,
                CanonicalReturnType: null,
                SyntheticErrorCode: 400,
                SyntheticErrorMessage: "CONNECTION_LAYER_INVALID");
        }

        var effectiveClientLayer = detectedLayer ?? (currentClientLayer > 0 ? currentClientLayer : registry.CanonicalLayer);
        if (!registry.IsValidLayer(effectiveClientLayer))
        {
            return new InboundTranscodeResult(
                Success: true,
                CanonicalBytes: null,
                DetectedClientLayer: effectiveClientLayer,
                ClientMethodName: null,
                ClientReturnType: null,
                CanonicalMethodName: null,
                CanonicalReturnType: null,
                SyntheticErrorCode: 400,
                SyntheticErrorMessage: "CONNECTION_LAYER_INVALID");
        }

        var srcSchema = registry.GetSchema(effectiveClientLayer);
        var dstSchema = registry.CanonicalServerSchema;

        // Parse request tree using client's layer schema (with cross-layer historical CID fallback)
        TlValue srcValue;
        try
        {
            var reader = new TlBinaryReader(payload);
            srcValue = reader.ReadBoxedObject(srcSchema);
        }
        catch (TlParseException ex) when (ex.UnknownConstructorId is uint unknownCid
            && !dstSchema.TryGetById(unknownCid, out _))
        {
            // Client sent a method/constructor unknown to both the bundle and Canonical Layer 237
            // (e.g. newly added client-specific L237 methods like messages.getShareTheme#761b1c73
            // or bots.exportBotToken#0063b089): return honest 400 METHOD_INVALID instead of forwarding
            // unparseable bytes that SessionServer drops with "Unsupported request".
            return new InboundTranscodeResult(
                Success: true,
                CanonicalBytes: null,
                DetectedClientLayer: detectedLayer,
                ClientMethodName: $"0x{unknownCid:x8}",
                ClientReturnType: "Object",
                CanonicalMethodName: null,
                CanonicalReturnType: null,
                SyntheticErrorCode: 400,
                SyntheticErrorMessage: "METHOD_INVALID");
        }

        if (srcValue is not TlObject srcObj)
        {
            return new InboundTranscodeResult(false, null, detectedLayer, null, null, null, null);
        }

        // Unwrap generic wrapper chain to discover the innermost RPC method for PendingRpcInfo tracking.
        // If the client sent a historical method CID (e.g. Android L237 sending messages.importChatInvite#6c50051c
        // or updates.getDifference#25939651), resolve the expected return type from the client's negotiated layer
        // (`srcSchema.TryGetFunction`) so responses match the client's active layer (e.g. ChatInviteJoinResult).
        var innerClientObj = UnwrapToInnermostQuery(srcObj);
        var clientMethodName = innerClientObj.Definition.Name;
        var clientReturnType = srcSchema.TryGetFunction(clientMethodName, out var activeLayerFuncDef)
            ? activeLayerFuncDef.ReturnType
            : innerClientObj.Definition.ReturnType;

        // Check if the innermost method exists in canonical schema (directly or via legacy alias)
        string canonicalMethodName;
        if (dstSchema.TryGetFunction(clientMethodName, out var canonicalInnerDef))
        {
            canonicalMethodName = canonicalInnerDef.Name;
        }
        else if (rules.TryGetLegacyMethodAlias(clientMethodName, out var aliased)
            && dstSchema.TryGetFunction(aliased, out canonicalInnerDef))
        {
            canonicalMethodName = canonicalInnerDef.Name;
        }
        else
        {
            // Method exists in client schema (e.g. obsolete Layer 2..71 method without a Canonical Layer 237
            // counterpart): return honest 400 METHOD_INVALID.
            return new InboundTranscodeResult(
                Success: true,
                CanonicalBytes: null,
                DetectedClientLayer: detectedLayer,
                ClientMethodName: clientMethodName,
                ClientReturnType: clientReturnType,
                CanonicalMethodName: null,
                CanonicalReturnType: null,
                SyntheticErrorCode: 400,
                SyntheticErrorMessage: "METHOD_INVALID");
        }

        // Transcode the entire wrapper + query tree into Canonical Layer 237
        var transcoded = TranscodeRequestObject(srcObj, srcSchema, dstSchema);
        if (transcoded == null)
        {
            return new InboundTranscodeResult(
                Success: true,
                CanonicalBytes: null,
                DetectedClientLayer: detectedLayer,
                ClientMethodName: clientMethodName,
                ClientReturnType: clientReturnType,
                CanonicalMethodName: null,
                CanonicalReturnType: null,
                SyntheticErrorCode: 400,
                SyntheticErrorMessage: "METHOD_INVALID");
        }

        var writer = new TlBinaryWriter(payload.Length + 64);
        writer.WriteValue(transcoded);

        return new InboundTranscodeResult(
            Success: true,
            CanonicalBytes: writer.ToArray(),
            DetectedClientLayer: detectedLayer,
            ClientMethodName: clientMethodName,
            ClientReturnType: clientReturnType,
            CanonicalMethodName: canonicalMethodName,
            CanonicalReturnType: canonicalInnerDef.ReturnType);
    }

    /// <summary>
    /// Transcodes an outgoing RPC result from Canonical Layer 237 into <paramref name="clientLayer"/>.
    /// </summary>
    public byte[] TranscodeRpcResultToClient(
        ReadOnlySpan<byte> canonicalPayload,
        int clientLayer,
        string? clientMethodName,
        string? clientReturnType,
        string? canonicalReturnType)
    {
        var srcSchema = registry.CanonicalServerSchema;
        var dstSchema = registry.GetSchema(clientLayer);

        var reader = new TlBinaryReader(canonicalPayload);
        TlValue canonicalVal;
        if (!string.IsNullOrEmpty(canonicalReturnType) && canonicalReturnType != "X" && canonicalReturnType != "Object")
        {
            canonicalVal = reader.ReadReturnValue(srcSchema, canonicalReturnType);
        }
        else
        {
            canonicalVal = reader.ReadBoxedObject(srcSchema);
        }

        TlValue? targetVal;
        if (!string.IsNullOrEmpty(clientMethodName)
            && !string.IsNullOrEmpty(clientReturnType)
            && rules.TryAdaptRpcResponse(
                clientMethodName,
                clientReturnType,
                canonicalVal,
                srcSchema,
                dstSchema,
                TranscodeValue,
                out var adapted))
        {
            targetVal = adapted;
        }
        else
        {
            var targetRet = !string.IsNullOrEmpty(clientReturnType) && clientReturnType != "X"
                ? clientReturnType
                : (canonicalReturnType ?? "Object");
            var (isVec, isBareVec, elemType) = TlSchemaParser.UnwrapVector(targetRet);
            targetVal = TranscodeValue(canonicalVal, srcSchema, dstSchema, elemType, isVec, isBareVec, clientMethodName ?? "rpc_result", "result");
        }

        if (targetVal == null)
        {
            throw new InvalidOperationException(
                $"Failed to transcode RPC result for {clientMethodName ?? "unknown"} from layer {srcSchema.Layer} to {clientLayer}.");
        }

        var writer = new TlBinaryWriter(canonicalPayload.Length + 64);
        writer.WriteValue(targetVal);
        return writer.ToArray();
    }

    /// <summary>
    /// Transcodes an unsolicited server push (boxed Updates object) from Canonical Layer 237 into <paramref name="clientLayer"/>.
    /// </summary>
    public byte[] TranscodePushToClient(ReadOnlySpan<byte> canonicalPayload, int clientLayer)
    {
        var srcSchema = registry.CanonicalServerSchema;
        var dstSchema = registry.GetSchema(clientLayer);

        var reader = new TlBinaryReader(canonicalPayload);
        var canonicalVal = reader.ReadBoxedObject(srcSchema);
        var targetVal = TranscodeValue(canonicalVal, srcSchema, dstSchema, "Updates", false, false, "push", "updates")
            ?? throw new InvalidOperationException($"Failed to transcode push update to layer {clientLayer}.");

        var writer = new TlBinaryWriter(canonicalPayload.Length + 64);
        writer.WriteValue(targetVal);
        return writer.ToArray();
    }

    private TlObject? TranscodeRequestObject(TlObject srcObj, TlLayerSchema srcSchema, TlLayerSchema dstSchema)
    {
        var srcName = srcObj.Definition.Name;

        // Normalize legacy invokeWithLayer2..18 AND generic invokeWithLayer(L, query) -> invokeWithLayer(237, transcodedQuery).
        // Note: SessionServer's InvokeWithLayerHandler throws NotSupportedException if Query is not initConnection
        // (Layers 2..8 predate initConnection!). Since GatewayServer already persisted clientLayer = L,
        // unwrap invokeWithLayer when the inner query is not initConnection so Layers 2..8 work natively.
        if (srcName == "invokeWithLayer" || registry.TryResolveInvokeWithLayerLegacy(srcObj.Definition.ConstructorId, out _))
        {
            if (srcObj.GenericQuery is not TlObject innerQ)
            {
                return null;
            }

            var transcodedInner = TranscodeRequestObject(innerQ, srcSchema, dstSchema);
            if (transcodedInner == null)
            {
                return null;
            }

            if (transcodedInner.Definition.Name != "initConnection")
            {
                return transcodedInner;
            }

            var invDef = dstSchema.FunctionsByName["invokeWithLayer"];
            return new TlObject(
                invDef,
                new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["layer"] = new TlInt(registry.CanonicalLayer),
                    ["query"] = transcodedInner
                },
                genericQuery: transcodedInner);
        }

        // Resolve target function definition (direct match or legacy method alias)
        if (!dstSchema.TryGetFunction(srcName, out var dstDef))
        {
            if (rules.TryGetLegacyMethodAlias(srcName, out var aliased)
                && dstSchema.TryGetFunction(aliased, out var aliasedDef))
            {
                dstDef = aliasedDef;
            }
            else
            {
                return null;
            }
        }

        return TranscodeObjectToDefinition(srcObj, srcSchema, dstDef, dstSchema, isRequestContext: true);
    }

    public TlValue? TranscodeValue(
        TlValue value,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        string targetBaseType,
        bool targetIsVector,
        bool targetIsBareVector,
        string ownerName,
        string fieldName)
    {
        // --- Vector handling ---
        if (targetIsVector)
        {
            if (value is TlVector srcVec)
            {
                return TranscodeVector(srcVec, srcSchema, dstSchema, targetBaseType, targetIsBareVector, ownerName, fieldName);
            }

            // Single value coerced into 1-element vector
            var single = TranscodeValue(value, srcSchema, dstSchema, targetBaseType, false, false, ownerName, fieldName);
            return single != null
                ? new TlVector([single], targetBaseType, targetIsBareVector)
                : new TlVector([], targetBaseType, targetIsBareVector);
        }

        // --- Primitive & cross-type coercions ---
        switch (targetBaseType)
        {
            case "int":
                return CoerceToInt(value, srcSchema.Layer, dstSchema.Layer, ownerName, fieldName);
            case "long":
                return CoerceToLong(value, srcSchema.Layer, dstSchema.Layer, ownerName, fieldName);
            case "double":
                return value switch
                {
                    TlDouble d => d,
                    TlInt i => new TlDouble(i.Value),
                    TlLong l => new TlDouble(l.Value),
                    _ => new TlDouble(0.0)
                };
            case "string":
                return CoerceToString(value);
            case "bytes":
                return value switch
                {
                    TlBytes b => b,
                    TlString s => new TlBytes(Encoding.UTF8.GetBytes(s.Value)),
                    _ => new TlBytes([])
                };
            case "int128":
                return value is TlInt128 i128 ? i128 : new TlInt128(new byte[16]);
            case "int256":
                return value is TlInt256 i256 ? i256 : new TlInt256(new byte[32]);
            case "Bool":
                return value is TlBool bo ? bo : TlBool.False;
            case "true":
                return value is TlBool { Value: true } ? TlBool.True : null;
        }

        // --- Special cross-type boxed coercions ---
        // string -> TextWithEntities
        if (targetBaseType == "TextWithEntities" && value is TlString strVal
            && dstSchema.TryGetType("textWithEntities", out var tweDef))
        {
            return new TlObject(tweDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["text"] = strVal,
                ["entities"] = new TlVector([], "MessageEntity")
            });
        }

        // int/long -> Peer (e.g. legacy from_id:int or recent_voters -> Peer)
        if (targetBaseType == "Peer" && value is TlInt or TlLong && dstSchema.TryGetType("peerUser", out var puDef))
        {
            var rawId = value is TlLong l ? l.Value : id32Mapper.ToInt64(((TlInt)value).Value);
            var idParam = puDef.ParamsByName["user_id"];
            return new TlObject(puDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["user_id"] = idParam.BaseType == "long" ? new TlLong(rawId) : new TlInt(id32Mapper.ToInt32(rawId))
            });
        }

        // int -> RecentStory (user/channel stories_max_id L160..215 -> L216+)
        if (targetBaseType == "RecentStory" && value is TlInt storyId && dstSchema.TryGetType("recentStory", out var rsDef))
        {
            return new TlObject(rsDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["max_id"] = storyId
            });
        }

        // Vector<string> -> ChatReactions (L136..146 -> L147+)
        if (targetBaseType == "ChatReactions" && value is TlVector emoVec)
        {
            if (emoVec.Items.Count == 0 && dstSchema.TryGetType("chatReactionsNone", out var crNone))
            {
                return new TlObject(crNone, new Dictionary<string, TlValue>());
            }

            if (dstSchema.TryGetType("chatReactionsSome", out var crSome)
                && dstSchema.TryGetType("reactionEmoji", out var reDef))
            {
                var items = new List<TlValue>(emoVec.Items.Count);
                foreach (var it in emoVec.Items)
                {
                    if (it is TlString es)
                    {
                        items.Add(new TlObject(reDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                        {
                            ["emoticon"] = es
                        }));
                    }
                }

                return new TlObject(crSome, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["reactions"] = new TlVector(items, "Reaction")
                });
            }
        }

        // int -> InputMessage (legacy channels.getMessages#93d7b347 / messages.getMessages#4222fa74 Vector<int> -> Vector<InputMessage>)
        if (targetBaseType == "InputMessage" && value is TlInt msgId && dstSchema.TryGetType("inputMessageID", out var imDef))
        {
            return new TlObject(imDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["id"] = msgId
            });
        }

        // int -> PeerColor (legacy color:int -> peerColor)
        if (targetBaseType == "PeerColor" && value is TlInt colorVal && dstSchema.TryGetType("peerColor", out var pcDef))
        {
            return new TlObject(pcDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["color"] = colorVal
            });
        }

        // string -> Reaction (legacy emoticon:string -> Reaction)
        if (targetBaseType == "Reaction" && value is TlString reactionStr)
        {
            if (string.IsNullOrEmpty(reactionStr.Value) && dstSchema.TryGetType("reactionEmpty", out var reEmpty))
            {
                return new TlObject(reEmpty, new Dictionary<string, TlValue>());
            }

            if (dstSchema.TryGetType("reactionEmoji", out var reEmoji))
            {
                return new TlObject(reEmoji, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["emoticon"] = reactionStr
                });
            }
        }

        // Bool/true -> PaidReactionPrivacy (legacy anonymous:true -> paidReactionPrivacyAnonymous/Default)
        if (targetBaseType == "PaidReactionPrivacy" && value is TlBool anonBool)
        {
            var ctorName = anonBool.Value ? "paidReactionPrivacyAnonymous" : "paidReactionPrivacyDefault";
            if (dstSchema.TryGetType(ctorName, out var prpDef))
            {
                return new TlObject(prpDef, new Dictionary<string, TlValue>());
            }
        }

        // int/long -> InputPeer (legacy user_id -> inputPeerUser)
        if (targetBaseType == "InputPeer" && value is TlInt or TlLong && dstSchema.TryGetType("inputPeerUser", out var ipuDef))
        {
            var rawId = value is TlLong l ? l.Value : id32Mapper.ToInt64(((TlInt)value).Value);
            var idParam = ipuDef.ParamsByName["user_id"];
            return new TlObject(ipuDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["user_id"] = idParam.BaseType == "long" ? new TlLong(rawId) : new TlInt(id32Mapper.ToInt32(rawId)),
                ["access_hash"] = new TlLong(0)
            });
        }

        // string -> Vector<RestrictionReason> handled in TranscodeVector; reverse Vector<RestrictionReason> -> string in CoerceToString!

        // --- Boxed object transcoding ---
        if (value is TlBool boxedBool)
        {
            return boxedBool;
        }

        if (value is TlVector boxedVec)
        {
            return TranscodeVector(boxedVec, srcSchema, dstSchema, boxedVec.ElementType, boxedVec.IsBare, ownerName, fieldName);
        }

        if (value is TlObject srcObj)
        {
            return TranscodeBoxedObject(srcObj, srcSchema, dstSchema, targetBaseType);
        }

        return value;
    }

    private TlVector TranscodeVector(
        TlVector srcVec,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        string targetElementType,
        bool targetIsBareVector,
        string ownerName,
        string fieldName)
    {
        var (nestedVec, nestedBare, nestedElem) = TlSchemaParser.UnwrapVector(targetElementType);
        var outItems = new List<TlValue>(srcVec.Items.Count);
        var filterUnknownElements = targetElementType is "Update" or "MessageEntity" or "DocumentAttribute" or "PhotoSize" or "VideoSize" or "EmojiKeyword";

        foreach (var item in srcVec.Items)
        {
            if (filterUnknownElements && item is TlObject objItem)
            {
                var existsDirectly = dstSchema.TryGetType(objItem.Definition.Name, out _);
                if (!existsDirectly && !HasSpecialObjectRewrite(objItem, dstSchema, targetElementType))
                {
                    // Cleanly filter out subtype unknown to target layer (e.g. new Update/MessageEntity on old client).
                    continue;
                }
            }

            var converted = TranscodeValue(item, srcSchema, dstSchema, nestedElem, nestedVec, nestedBare, ownerName, fieldName);
            if (converted != null)
            {
                outItems.Add(converted);
            }
        }

        return new TlVector(outItems, targetElementType, targetIsBareVector);
    }

    private TlValue? TranscodeBoxedObject(
        TlObject srcObj,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        string expectedBoxedType)
    {
        // First check explicit semantic structural rewrites (User L2..23, KeyboardButton L235+, ChannelAdminRights, etc.)
        if (rules.TryRewriteObject(srcObj, srcSchema, dstSchema, expectedBoxedType, TranscodeValue, out var rewritten))
        {
            return rewritten;
        }

        var name = srcObj.Definition.Name;

        // Direct constructor name match in target schema
        if (dstSchema.TryGetByName(name, srcObj.Definition.IsFunction, out var dstDef))
        {
            return TranscodeObjectToDefinition(srcObj, srcSchema, dstDef, dstSchema, isRequestContext: srcObj.Definition.IsFunction);
        }

        // Graceful degradation when a boxed subtype does not exist in target layer
        return expectedBoxedType switch
        {
            "MessageAction" when dstSchema.TryGetType("messageActionEmpty", out var mae)
                => new TlObject(mae, new Dictionary<string, TlValue>()),
            "MessageMedia" when dstSchema.TryGetType("messageMediaUnsupported", out var mmu)
                => new TlObject(mmu, new Dictionary<string, TlValue>()),
            "MessageMedia" when dstSchema.TryGetType("messageMediaEmpty", out var mme)
                => new TlObject(mme, new Dictionary<string, TlValue>()),
            "EmojiStatus" when dstSchema.TryGetType("emojiStatusEmpty", out var ese)
                => new TlObject(ese, new Dictionary<string, TlValue>()),
            "KeyboardButton" when dstSchema.TryGetType("keyboardButton", out var kb) && !kb.ParamsByName.ContainsKey("type")
                => new TlObject(kb, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["text"] = srcObj.TryGetField("text", out var t) ? t : new TlString(string.Empty)
                }),
            "ChatTheme" when dstSchema.TryGetType("chatThemeEmpty", out var cte)
                => new TlObject(cte, new Dictionary<string, TlValue>()),
            "NotificationSound" when dstSchema.TryGetType("notificationSoundDefault", out var nsd)
                => new TlObject(nsd, new Dictionary<string, TlValue>()),
            "Reaction" when dstSchema.TryGetType("reactionEmpty", out var re)
                => new TlObject(re, new Dictionary<string, TlValue>()),
            "PeerColor" when dstSchema.TryGetType("peerColor", out var pc)
                => new TlObject(pc, new Dictionary<string, TlValue>()),
            _ => rules.BuildDefaultBoxedObject(expectedBoxedType, dstSchema)
        };
    }

    private TlObject TranscodeObjectToDefinition(
        TlObject srcObj,
        TlLayerSchema srcSchema,
        TlDefinition dstDef,
        TlLayerSchema dstSchema,
        bool isRequestContext)
    {
        var preparedFields = rules.PrepareSourceFieldsForTarget(srcObj, srcSchema, dstDef, dstSchema, TranscodeValue);
        var outFields = new Dictionary<string, TlValue>(dstDef.Params.Length, StringComparer.Ordinal);
        TlValue? outGenericQuery = null;

        foreach (var p in dstDef.Params)
        {
            if (p.IsFlagsMask)
            {
                continue;
            }

            if (p.IsGenericQuery)
            {
                var qVal = srcObj.GenericQuery ?? (preparedFields.TryGetValue(p.Name, out var qf) ? qf : null);
                if (qVal is TlObject qObj)
                {
                    outGenericQuery = isRequestContext
                        ? TranscodeRequestObject(qObj, srcSchema, dstSchema)
                        : TranscodeBoxedObject(qObj, srcSchema, dstSchema, "Object");
                    if (outGenericQuery != null)
                    {
                        outFields[p.Name] = outGenericQuery;
                    }
                }

                continue;
            }

            if (preparedFields.TryGetValue(p.Name, out var srcFieldVal))
            {
                if (p.IsFlagTrue)
                {
                    if (srcFieldVal is TlBool { Value: true })
                    {
                        outFields[p.Name] = TlBool.True;
                    }

                    continue;
                }

                // Special case: ChatReactions -> Vector<string> (downgrading chatFull/channelFull.available_reactions for L136..146)
                if (p.IsVector && p.BaseType == "string" && srcFieldVal is TlObject reactionsObj
                    && reactionsObj.Definition.ReturnType == "ChatReactions")
                {
                    outFields[p.Name] = ExtractReactionStrings(reactionsObj);
                    continue;
                }

                var converted = TranscodeValue(srcFieldVal, srcSchema, dstSchema, p.BaseType, p.IsVector, p.IsBareVector, dstDef.Name, p.Name);
                if (converted != null)
                {
                    outFields[p.Name] = converted;
                }
                else if (!p.IsOptional)
                {
                    var defVal = rules.BuildDefaultValue(p, dstSchema);
                    if (defVal != null)
                    {
                        outFields[p.Name] = defVal;
                    }
                }
            }
            else if (!p.IsOptional)
            {
                var defVal = rules.BuildDefaultValue(p, dstSchema);
                if (defVal != null)
                {
                    outFields[p.Name] = defVal;
                }
            }
        }

        // Enforce shared-flag-bit integrity: if a shared FlagGroup has some non-true siblings present
        // and another non-true sibling missing, try to default-fill the missing sibling so valid pairs stay intact;
        // otherwise TlBinaryWriter.ComputeFlagMasks will cleanly clear the entire bit.
        foreach (var group in dstDef.FlagGroups)
        {
            if (!group.HasNonTrueParam || group.Params.Length <= 1)
            {
                continue;
            }

            var anyNonTruePresent = group.Params.Any(p => !p.IsFlagTrue && outFields.ContainsKey(p.Name));
            if (!anyNonTruePresent)
            {
                continue;
            }

            foreach (var p in group.Params)
            {
                if (!p.IsFlagTrue && !outFields.ContainsKey(p.Name))
                {
                    var defVal = rules.BuildDefaultValue(p, dstSchema);
                    if (defVal != null)
                    {
                        outFields[p.Name] = defVal;
                    }
                }
            }
        }

        return new TlObject(dstDef, outFields, outGenericQuery);
    }

    private TlInt? CoerceToInt(TlValue value, int srcLayer, int dstLayer, string ownerName, string fieldName)
    {
        switch (value)
        {
            case TlInt i:
                return i;
            case TlLong l:
                if (Id32Mapper.IsPeerIdField(ownerName, fieldName))
                {
                    return new TlInt(id32Mapper.ToInt32(l.Value));
                }

                // Hashes, offsets, sizes: preserve 0, otherwise truncate cleanly
                return new TlInt(unchecked((int)l.Value));
            case TlObject obj:
                // Peer -> int (user_id / chat_id / channel_id)
                if (obj.Definition.Name is "peerUser" or "peerChat" or "peerChannel")
                {
                    var peerIdVal = obj.Fields.Values.FirstOrDefault();
                    if (peerIdVal is TlLong pl) return new TlInt(id32Mapper.ToInt32(pl.Value));
                    if (peerIdVal is TlInt pi) return pi;
                }

                // RecentStory -> int (max_id)
                if (obj.Definition.Name == "recentStory" && obj.TryGetField("max_id", out var mv) && mv is TlInt mi)
                {
                    return mi;
                }

                return new TlInt(0);
            default:
                return new TlInt(0);
        }
    }

    private TlLong CoerceToLong(TlValue value, int srcLayer, int dstLayer, string ownerName, string fieldName)
    {
        switch (value)
        {
            case TlLong l:
                return l;
            case TlInt i:
                if (Id32Mapper.IsPeerIdField(ownerName, fieldName))
                {
                    return new TlLong(id32Mapper.ToInt64(i.Value));
                }

                return new TlLong(i.Value);
            case TlObject obj when obj.Definition.Name is "peerUser" or "peerChat" or "peerChannel":
                var peerIdVal = obj.Fields.Values.FirstOrDefault();
                if (peerIdVal is TlLong pl) return pl;
                if (peerIdVal is TlInt pi) return new TlLong(id32Mapper.ToInt64(pi.Value));
                return new TlLong(0L);
            default:
                return new TlLong(0L);
        }
    }

    private static TlString CoerceToString(TlValue value)
    {
        switch (value)
        {
            case TlString s:
                return s;
            case TlBytes b:
                return new TlString(Encoding.UTF8.GetString(b.Value));
            case TlObject obj:
                // TextWithEntities -> string
                if (obj.TryGetField("text", out var tv) && tv is TlString ts)
                {
                    return ts;
                }

                // ChatTheme -> emoticon string
                if (obj.TryGetField("emoticon", out var ev) && ev is TlString es)
                {
                    return es;
                }

                return new TlString(string.Empty);
            case TlVector vec:
                // Vector<RestrictionReason> -> first reason string (Layers 46..99)
                foreach (var item in vec.Items)
                {
                    if (item is TlObject ro && ro.TryGetField("text", out var rtv) && rtv is TlString rts)
                    {
                        return rts;
                    }
                }

                return new TlString(string.Empty);
            default:
                return new TlString(string.Empty);
        }
    }

    private static TlVector ExtractReactionStrings(TlObject reactionsObj)
    {
        var list = new List<TlValue>();
        if (reactionsObj.TryGetField("reactions", out var rv) && rv is TlVector rvec)
        {
            foreach (var item in rvec.Items.OfType<TlObject>())
            {
                if (item.TryGetField("emoticon", out var ev) && ev is TlString es)
                {
                    list.Add(es);
                }
            }
        }

        return new TlVector(list, "string");
    }

    private static bool HasSpecialObjectRewrite(TlObject obj, TlLayerSchema dstSchema, string expectedType)
    {
        var n = obj.Definition.Name;
        if (n is "user" or "userSelf" or "userContact" or "userRequest" or "userForeign" or "userDeleted") return true;
        if (n.StartsWith("keyboardButton", StringComparison.Ordinal) || n.StartsWith("keyboardInlineButton", StringComparison.Ordinal)) return true;
        if (n is "chatAdminRights" or "channelAdminRights" or "chatBannedRights" or "channelBannedRights") return true;
        return false;
    }

    private static TlObject UnwrapToInnermostQuery(TlObject obj)
    {
        var cur = obj;
        var guard = 0;
        while (cur.GenericQuery is TlObject next && guard++ < 16)
        {
            cur = next;
        }

        return cur;
    }

    /// <summary>
    /// Lightweight pre-scan through outer MTProto/API wrapper constructors (invokeAfterMsg, invokeAfterMsgs,
    /// invokeWithoutUpdates, invokeWithMessagesRange, invokeWithTakeout, invokeWithBusinessConnection,
    /// invokeWithLayer, invokeWithLayer2..18, gzip_packed) to detect the declared layer before parsing.
    /// </summary>
    public int? DetectLayerInWrapperChain(ReadOnlySpan<byte> payload, int depth = 0)
    {
        if (depth > 16 || payload.Length < 4)
        {
            return null;
        }

        var cid = BinaryPrimitives.ReadUInt32LittleEndian(payload);

        // invokeWithLayer#da9b0d0d layer:int query:!X = X;
        if (cid == ObjectIdConsts.InvokeWithLayer && payload.Length >= 8)
        {
            return BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        }

        // Legacy Layers 2..18 invokeWithLayer2..18
        if (registry.TryResolveInvokeWithLayerLegacy(cid, out var legacyLayer))
        {
            return legacyLayer;
        }

        // Unwrapped legacy initConnection variants (when client did not wrap in invokeWithLayer)
        if (cid == 0x69796de9) return 66;
        if (cid == 0xc7481da6) return 71;
        if (cid == 0x785188b8) return 108;

        // gzip_packed#3072cfa1
        if (cid == TlSchemaParser.GzipPackedConstructorId)
        {
            var r = new TlBinaryReader(payload);
            _ = r.ReadUInt32();
            var unpacked = TlBinaryReader.Gunzip(r.ReadBytes());
            return DetectLayerInWrapperChain(unpacked, depth + 1);
        }

        // invokeWithoutUpdates#bf9459b7 query:!X
        if (cid == 0xbf9459b7 && payload.Length > 4)
        {
            return DetectLayerInWrapperChain(payload[4..], depth + 1);
        }

        // invokeAfterMsg#cb9f372d msg_id:long query:!X
        if (cid == 0xcb9f372d && payload.Length > 12)
        {
            return DetectLayerInWrapperChain(payload[12..], depth + 1);
        }

        // invokeAfterMsgs#3dc4b4f0 msg_ids:Vector<long> query:!X
        if (cid == 0x3dc4b4f0 && payload.Length > 12)
        {
            var r = new TlBinaryReader(payload);
            _ = r.ReadUInt32();
            if (r.ReadUInt32() == TlSchemaParser.VectorConstructorId)
            {
                var count = r.ReadInt32();
                if (count >= 0 && count <= 10000 && r.Remaining >= count * 8)
                {
                    return DetectLayerInWrapperChain(payload[(r.Position + count * 8)..], depth + 1);
                }
            }
        }

        // invokeWithTakeout#aca9fd2e takeout_id:long query:!X
        if (cid == 0xaca9fd2e && payload.Length > 12)
        {
            return DetectLayerInWrapperChain(payload[12..], depth + 1);
        }

        // invokeWithBusinessConnection#dd289f8e connection_id:string query:!X
        if (cid == 0xdd289f8e && payload.Length > 8)
        {
            var r = new TlBinaryReader(payload);
            _ = r.ReadUInt32();
            _ = r.ReadString();
            if (r.Remaining >= 4)
            {
                return DetectLayerInWrapperChain(payload[r.Position..], depth + 1);
            }
        }

        // invokeWithMessagesRange#365275f2 range:MessageRange query:!X (MessageRange = ctor(4)+min_id(4)+max_id(4) = 12B)
        if (cid == 0x365275f2 && payload.Length > 16)
        {
            return DetectLayerInWrapperChain(payload[16..], depth + 1);
        }

        return null;
    }

    /// <summary>
    /// Fast check verifying that a payload (peeling outer invokeWith*/invokeAfter* wrappers) uses
    /// constructor IDs natively valid in the canonical schema so Layer 237 clients take the zero-rewrite
    /// fast path, while historical CIDs (e.g. Android DrKLO sending updates.getDifference#25939651 or
    /// messages.importChatInvite#6c50051c) or unbundled methods fall through to normalization / 400 METHOD_INVALID.
    /// </summary>
    public bool IsValidInCanonicalSchema(ReadOnlySpan<byte> payload, int depth = 0)
    {
        if (depth > 16 || payload.Length < 4)
        {
            return true;
        }

        var cid = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (!registry.CanonicalServerSchema.TryGetById(cid, out _))
        {
            return false;
        }

        // invokeWithLayer#da9b0d0d layer:int query:!X
        if (cid == ObjectIdConsts.InvokeWithLayer && payload.Length >= 12)
        {
            return IsValidInCanonicalSchema(payload[8..], depth + 1);
        }

        // invokeWithoutUpdates#bf9459b7 query:!X
        if (cid == 0xbf9459b7 && payload.Length >= 8)
        {
            return IsValidInCanonicalSchema(payload[4..], depth + 1);
        }

        // invokeAfterMsg#cb9f372d msg_id:long query:!X
        if (cid == 0xcb9f372d && payload.Length >= 16)
        {
            return IsValidInCanonicalSchema(payload[12..], depth + 1);
        }

        // invokeAfterMsgs#3dc4b4f0 msg_ids:Vector<long> query:!X
        if (cid == 0x3dc4b4f0 && payload.Length >= 16)
        {
            var r = new TlBinaryReader(payload);
            _ = r.ReadUInt32();
            if (r.ReadUInt32() == TlSchemaParser.VectorConstructorId)
            {
                var count = r.ReadInt32();
                if (count >= 0 && count <= 10000 && r.Remaining >= count * 8 + 4)
                {
                    return IsValidInCanonicalSchema(payload[(r.Position + count * 8)..], depth + 1);
                }
            }

            return true;
        }

        // invokeWithTakeout#aca9fd2e takeout_id:long query:!X
        if (cid == 0xaca9fd2e && payload.Length >= 16)
        {
            return IsValidInCanonicalSchema(payload[12..], depth + 1);
        }

        // invokeWithBusinessConnection#dd289f8e connection_id:string query:!X
        if (cid == 0xdd289f8e && payload.Length >= 8)
        {
            try
            {
                var r = new TlBinaryReader(payload);
                _ = r.ReadUInt32();
                _ = r.ReadBytes();
                if (r.Remaining >= 4)
                {
                    return IsValidInCanonicalSchema(payload[r.Position..], depth + 1);
                }
            }
            catch (TlParseException)
            {
                return true;
            }

            return true;
        }

        // invokeWithMessagesRange#365275f2 range:MessageRange query:!X
        if (cid == 0x365275f2 && payload.Length >= 20)
        {
            return IsValidInCanonicalSchema(payload[16..], depth + 1);
        }

        return true;
    }
}
