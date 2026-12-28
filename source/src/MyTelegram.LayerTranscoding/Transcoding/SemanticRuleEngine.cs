using MyTelegram.LayerTranscoding.Codec;
using MyTelegram.LayerTranscoding.Schema;

namespace MyTelegram.LayerTranscoding.Transcoding;

/// <summary>
/// Semantic migration rules covering non-trivial structural TL changes across Layers 2..237
/// where automatic field-by-name matching alone is insufficient.
/// </summary>
public sealed class SemanticRuleEngine()
{
    private static readonly FrozenDictionary<string, string> LegacyMethodAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["messages.setWebViewResult"] = "messages.sendWebViewResultMessage",
            ["channels.createForumTopic"] = "messages.createForumTopic",
            ["channels.editForumTopic"] = "messages.editForumTopic",
            ["channels.getForumTopics"] = "messages.getForumTopics",
            ["channels.getForumTopicsByID"] = "messages.getForumTopicsByID",
            ["channels.updatePinnedForumTopic"] = "messages.updatePinnedForumTopic",
            ["channels.reorderPinnedForumTopics"] = "messages.reorderPinnedForumTopics",
            ["channels.deleteTopicHistory"] = "messages.deleteTopicHistory",
            ["channels.deleteUserHistory"] = "channels.deleteParticipantHistory",
            ["channels.editAbout"] = "messages.editChatAbout",
            ["channels.editCreator"] = "messages.editChatCreator",
            ["channels.exportInvite"] = "messages.exportChatInvite",
            ["channels.updatePinnedMessage"] = "messages.updatePinnedMessage",
            ["channels.kickFromChannel"] = "channels.editBanned",
            ["channels.getFutureCreatorAfterLeave"] = "messages.getFutureChatCreatorAfterLeave",
            ["channels.getSponsoredMessages"] = "messages.getSponsoredMessages",
            ["channels.viewSponsoredMessage"] = "messages.viewSponsoredMessage",
            ["channels.clickSponsoredMessage"] = "messages.clickSponsoredMessage",
            ["channels.reportSponsoredMessage"] = "messages.reportSponsoredMessage",
            ["messages.hideReportSpam"] = "messages.hidePeerSettingsBar",
            ["messages.forwardMessage"] = "messages.forwardMessages",
            ["messages.getAllChats"] = "messages.getChats",
            ["contacts.deleteContact"] = "contacts.deleteContacts",
            ["account.addNoPaidMessagesException"] = "account.toggleNoPaidMessagesException",
            ["users.getIsPremiumRequiredToContact"] = "users.getRequirementsToContact",
            ["help.getTermsOfService"] = "help.getTermsOfServiceUpdate",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> LegacyToUnifiedButtonTypeMap =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["keyboardButton"] = "buttonTypeDefault",
            ["keyboardButtonRequestPhone"] = "buttonTypeRequestPhone",
            ["keyboardButtonRequestGeoLocation"] = "buttonTypeRequestGeoLocation",
            ["keyboardButtonRequestPoll"] = "buttonTypeRequestPoll",
            ["keyboardButtonRequestPeer"] = "buttonTypeRequestPeer",
            ["inputKeyboardButtonRequestPeer"] = "inputButtonTypeRequestPeer",
            ["keyboardButtonSimpleWebView"] = "buttonTypeSimpleWebView",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> UnifiedToLegacyButtonTypeMap =
        LegacyToUnifiedButtonTypeMap.ToFrozenDictionary(kvp => kvp.Value, kvp => kvp.Key, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> LegacyToUnifiedInlineButtonTypeMap =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["keyboardButtonUrl"] = "inlineButtonTypeUrl",
            ["keyboardButtonUrlAuth"] = "inlineButtonTypeUrlAuth",
            ["inputKeyboardButtonUrlAuth"] = "inputInlineButtonTypeUrlAuth",
            ["keyboardButtonWebView"] = "inlineButtonTypeWebView",
            ["keyboardButtonCallback"] = "inlineButtonTypeCallback",
            ["keyboardButtonGame"] = "inlineButtonTypeGame",
            ["keyboardButtonBuy"] = "inlineButtonTypeBuy",
            ["keyboardButtonSwitchInline"] = "inlineButtonTypeSwitchInline",
            ["keyboardButtonUserProfile"] = "inlineButtonTypeUserProfile",
            ["inputKeyboardButtonUserProfile"] = "inputInlineButtonTypeUserProfile",
            ["keyboardButtonCopy"] = "inlineButtonTypeCopy",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> UnifiedToLegacyInlineButtonTypeMap =
        LegacyToUnifiedInlineButtonTypeMap.ToFrozenDictionary(kvp => kvp.Value, kvp => kvp.Key, StringComparer.Ordinal);

    public bool TryGetLegacyMethodAlias(string sourceMethodName, out string canonicalMethodName)
        => LegacyMethodAliases.TryGetValue(sourceMethodName, out canonicalMethodName!);

    /// <summary>
    /// Resolves structural constructor rewrites before standard field mapping runs.
    /// Returns true if the rule fully handled conversion and produced <paramref name="result"/>.
    /// </summary>
    public bool TryRewriteObject(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        string? expectedBoxedType,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue,
        [NotNullWhen(true)] out TlValue? result)
    {
        var name = src.Definition.Name;

        // 1. Layers 2..23 User subtypes <-> modern flagged `user`
        if (name == "user" && !dstSchema.TryGetType("user", out _))
        {
            result = DowngradeModernUserToLegacyUser(src, srcSchema, dstSchema, transcodeValue);
            return true;
        }

        if (name is "userSelf" or "userContact" or "userRequest" or "userForeign" or "userDeleted"
            && dstSchema.TryGetType("user", out var modernUserDef))
        {
            result = UpgradeLegacyUserToModernUser(src, srcSchema, dstSchema, modernUserDef, transcodeValue);
            return true;
        }

        // 1b. Layers 2..23 InputPeer / InputUser variants <-> Layer 46+ inputPeerUser / inputUser
        if (name is "inputPeerContact" or "inputPeerForeign"
            && dstSchema.TryGetType("inputPeerUser", out var ipuDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, ipuDef, transcodeValue);
            return true;
        }

        if (name == "inputPeerUser" && !dstSchema.TryGetType("inputPeerUser", out _)
            && dstSchema.TryGetType("inputPeerForeign", out var ipfDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, ipfDef, transcodeValue);
            return true;
        }

        if (name is "inputUserContact" or "inputUserForeign"
            && dstSchema.TryGetType("inputUser", out var iuDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, iuDef, transcodeValue);
            return true;
        }

        if (name == "inputUser" && !dstSchema.TryGetType("inputUser", out _)
            && dstSchema.TryGetType("inputUserForeign", out var iufDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, iufDef, transcodeValue);
            return true;
        }

        // 2. Layer 229+ KeyboardButton (with ButtonType) <-> Layer <= 228 specialized KeyboardButton*
        if (name == "keyboardButton"
            && src.Definition.ParamsByName.ContainsKey("type")
            && dstSchema.TryGetType("keyboardButton", out var dstKb)
            && !dstKb.ParamsByName.ContainsKey("type"))
        {
            result = ConvertUnifiedKeyboardButtonToLegacy(src, srcSchema, dstSchema, transcodeValue);
            return true;
        }

        if (expectedBoxedType != "KeyboardInlineButton"
            && !src.Definition.ParamsByName.ContainsKey("type")
            && LegacyToUnifiedButtonTypeMap.TryGetValue(name, out var btnTypeName)
            && dstSchema.TryGetType("keyboardButton", out var unifiedKb)
            && unifiedKb.ParamsByName.ContainsKey("type")
            && dstSchema.TryGetType(btnTypeName, out var btnTypeDef))
        {
            result = ConvertLegacyKeyboardButtonToUnified(src, srcSchema, dstSchema, unifiedKb, btnTypeDef, transcodeValue);
            return true;
        }

        // 3. Layer 229+ KeyboardInlineButton / KeyboardInlineButtonRow <-> Layer <= 228 KeyboardButton* / KeyboardButtonRow
        if (name == "keyboardInlineButton"
            && !dstSchema.TryGetType("keyboardInlineButton", out _)
            && (dstSchema.TryGetType("keyboardButton", out _) || dstSchema.TryGetType("keyboardButtonCallback", out _)))
        {
            result = ConvertUnifiedInlineButtonToLegacy(src, srcSchema, dstSchema, transcodeValue);
            return true;
        }

        if (LegacyToUnifiedInlineButtonTypeMap.TryGetValue(name, out var inlineTypeName)
            && (expectedBoxedType == "KeyboardInlineButton" || dstSchema.TryGetType("keyboardInlineButton", out _))
            && dstSchema.TryGetType("keyboardInlineButton", out var unifiedInlineKb)
            && dstSchema.TryGetType(inlineTypeName, out var inlineTypeDef))
        {
            result = ConvertLegacyInlineButtonToUnified(src, srcSchema, dstSchema, unifiedInlineKb, inlineTypeDef, transcodeValue);
            return true;
        }

        if (expectedBoxedType == "KeyboardInlineButton"
            && name != "keyboardInlineButton"
            && dstSchema.TryGetType("keyboardInlineButton", out var fallbackInlineKb)
            && (dstSchema.TryGetType("inlineButtonTypeDisabled", out var fallbackInlineTypeDef)
                || dstSchema.TryGetType("inlineButtonTypeCallback", out fallbackInlineTypeDef)))
        {
            result = ConvertLegacyInlineButtonToUnified(src, srcSchema, dstSchema, fallbackInlineKb, fallbackInlineTypeDef, transcodeValue);
            return true;
        }

        if (name == "keyboardButtonRow"
            && expectedBoxedType == "KeyboardInlineButtonRow"
            && dstSchema.TryGetType("keyboardInlineButtonRow", out var inlineRowDef))
        {
            result = ConvertRowToInlineRow(src, srcSchema, dstSchema, inlineRowDef, transcodeValue);
            return true;
        }

        if (name == "keyboardInlineButtonRow"
            && (expectedBoxedType == "KeyboardButtonRow" || !dstSchema.TryGetType("keyboardInlineButtonRow", out _))
            && dstSchema.TryGetType("keyboardButtonRow", out var legacyRowDef))
        {
            result = ConvertInlineRowToLegacyRow(src, srcSchema, dstSchema, legacyRowDef, transcodeValue);
            return true;
        }

        // 4. ChannelAdminRights <-> ChatAdminRights, ChannelBannedRights <-> ChatBannedRights (Layers 46..91 <-> 92+)
        if (name == "chatAdminRights" && expectedBoxedType == "ChannelAdminRights"
            && dstSchema.TryGetType("channelAdminRights", out var chAdminDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, chAdminDef, transcodeValue);
            return true;
        }

        if (name == "channelAdminRights" && expectedBoxedType == "ChatAdminRights"
            && dstSchema.TryGetType("chatAdminRights", out var chatAdminDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, chatAdminDef, transcodeValue);
            return true;
        }

        if (name == "chatBannedRights" && expectedBoxedType == "ChannelBannedRights"
            && dstSchema.TryGetType("channelBannedRights", out var chBannedDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, chBannedDef, transcodeValue);
            return true;
        }

        if (name == "channelBannedRights" && expectedBoxedType == "ChatBannedRights"
            && dstSchema.TryGetType("chatBannedRights", out var chatBannedDef))
        {
            result = RemapFieldsDirect(src, srcSchema, dstSchema, chatBannedDef, transcodeValue);
            return true;
        }

        // 5. Legacy updateShort with an update type absent in target layer -> empty `updates`
        if (name == "updateShort"
            && src.TryGetField("update", out var innerUpdateVal)
            && innerUpdateVal is TlObject innerUpdateObj
            && !dstSchema.TryGetType(innerUpdateObj.Definition.Name, out _)
            && dstSchema.TryGetType("updates", out var emptyUpdatesDef))
        {
            var date = src.TryGetField("date", out var dVal) && dVal is TlInt di ? di : new TlInt(0);
            result = new TlObject(emptyUpdatesDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["updates"] = new TlVector([], "Update"),
                ["users"] = new TlVector([], "User"),
                ["chats"] = new TlVector([], "Chat"),
                ["date"] = date,
                ["seq"] = new TlInt(0),
            });
            return true;
        }

        result = null;
        return false;
    }

    /// <summary>
    /// Augments a working copy of source fields before generic field-by-name projection into <paramref name="dstDef"/>.
    /// </summary>
    public Dictionary<string, TlValue> PrepareSourceFieldsForTarget(
        TlObject src,
        TlLayerSchema srcSchema,
        TlDefinition dstDef,
        TlLayerSchema dstSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var srcName = src.Definition.Name;
        var dstName = dstDef.Name;
        var fields = new Dictionary<string, TlValue>(src.Fields, StringComparer.Ordinal);

        if (srcName == "messages.setWebViewResult" && dstName == "messages.sendWebViewResultMessage"
            && fields["query_id"] is TlLong queryId)
            fields["bot_query_id"] = new TlString(queryId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // Before 229 a resale always showed the buyer. Handlers see the normalized layer.
        if (srcName == "inputInvoiceStarGiftResale" && srcSchema.Layer < 229 && dstSchema.Layer >= 229)
            fields["show_name"] = TlBool.True;

        // --- initConnection (Layers 9..110 -> 237) ---
        if (dstName == "initConnection")
        {
            if (!fields.ContainsKey("system_lang_code") && fields.TryGetValue("lang_code", out var lc))
            {
                fields["system_lang_code"] = lc;
            }

            if (!fields.ContainsKey("lang_pack"))
            {
                fields["lang_pack"] = new TlString(string.Empty);
            }
        }

        // --- message / messageService (Layers 2..118 <-> 119+) ---
        if (dstName is "message" or "messageService")
        {
            // peer_id <-> to_id
            if (fields.TryGetValue("peer_id", out var peerId) && !fields.ContainsKey("to_id"))
            {
                fields["to_id"] = peerId;
            }
            else if (fields.TryGetValue("to_id", out var toId) && !fields.ContainsKey("peer_id"))
            {
                fields["peer_id"] = toId;
            }

            // reply_to:MessageReplyHeader <-> reply_to_msg_id:int
            if (fields.TryGetValue("reply_to", out var replyToVal) && replyToVal is TlObject replyHeader
                && replyHeader.TryGetField("reply_to_msg_id", out var replyMsgId)
                && !fields.ContainsKey("reply_to_msg_id"))
            {
                fields["reply_to_msg_id"] = replyMsgId;
            }
            else if (fields.TryGetValue("reply_to_msg_id", out var oldReplyId) && oldReplyId is TlInt
                && !fields.ContainsKey("reply_to")
                && dstSchema.TryGetType("messageReplyHeader", out var replyHeaderDef))
            {
                fields["reply_to"] = new TlObject(replyHeaderDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["reply_to_msg_id"] = oldReplyId
                });
            }

            // Legacy Layer 18..23 `flags:int` (non-# int bitmask: bit0=unread, bit1=out, bit4=mentioned, bit5=media_unread)
            if (dstDef.ParamsByName.TryGetValue("flags", out var dstFlagsP) && dstFlagsP.BaseType == "int")
            {
                var legacyFlags = 0;
                if (IsTruthy(fields, "out")) legacyFlags |= 2;
                if (IsTruthy(fields, "mentioned")) legacyFlags |= 16;
                if (IsTruthy(fields, "media_unread")) legacyFlags |= 32;
                fields["flags"] = new TlInt(legacyFlags);
            }
            else if (src.Definition.ParamsByName.TryGetValue("flags", out var srcFlagsP) && srcFlagsP.BaseType == "int"
                && fields.TryGetValue("flags", out var lfVal) && lfVal is TlInt lf)
            {
                if ((lf.Value & 2) != 0) fields["out"] = TlBool.True;
                if ((lf.Value & 16) != 0) fields["mentioned"] = TlBool.True;
                if ((lf.Value & 32) != 0) fields["media_unread"] = TlBool.True;
            }

            // Layer 2 `unread:Bool`
            if (dstDef.ParamsByName.ContainsKey("unread") && !fields.ContainsKey("unread"))
            {
                fields["unread"] = TlBool.False;
            }

            // Layer 46..71 caption lived on messageMediaPhoto / messageMediaDocument
            if (dstSchema.Layer <= 71 && fields.TryGetValue("message", out var msgText)
                && fields.TryGetValue("media", out var mediaVal) && mediaVal is TlObject mediaObj
                && mediaObj.Definition.Name is "messageMediaPhoto" or "messageMediaDocument")
            {
                var clonedMediaFields = new Dictionary<string, TlValue>(mediaObj.Fields, StringComparer.Ordinal)
                {
                    ["caption"] = msgText
                };
                fields["media"] = new TlObject(mediaObj.Definition, clonedMediaFields);
            }
        }

        // --- messages.sendMedia (Layer 46..71 caption inside inputMediaUploaded* -> message) ---
        if (dstName == "messages.sendMedia" && !fields.ContainsKey("message"))
        {
            if (fields.TryGetValue("media", out var mediaVal) && mediaVal is TlObject mediaObj
                && mediaObj.TryGetField("caption", out var capVal))
            {
                fields["message"] = capVal;
            }
            else
            {
                fields["message"] = new TlString(string.Empty);
            }
        }

        // --- messages.getDialogs (Layers 2..45: offset/max_id -> offset_date/offset_id/offset_peer/hash) ---
        if (dstName == "messages.getDialogs" && srcSchema.Layer <= 45)
        {
            if (!fields.ContainsKey("offset_id") && fields.TryGetValue("max_id", out var maxId))
            {
                fields["offset_id"] = maxId;
            }

            fields.TryAdd("offset_date", new TlInt(0));
            fields.TryAdd("offset_id", new TlInt(0));
            if (!fields.ContainsKey("offset_peer") && dstSchema.TryGetType("inputPeerEmpty", out var emptyPeer))
            {
                fields["offset_peer"] = new TlObject(emptyPeer, new Dictionary<string, TlValue>());
            }

            fields.TryAdd("hash", new TlLong(0));
        }

        // --- messages.getHistory (Layers 2..45: offset -> add_offset) ---
        if (dstName == "messages.getHistory" && srcSchema.Layer <= 45)
        {
            if (!fields.ContainsKey("add_offset") && fields.TryGetValue("offset", out var off))
            {
                fields["add_offset"] = off;
            }

            fields.TryAdd("offset_id", new TlInt(0));
            fields.TryAdd("offset_date", new TlInt(0));
            fields.TryAdd("add_offset", new TlInt(0));
            fields.TryAdd("min_id", new TlInt(0));
            fields.TryAdd("hash", new TlLong(0));
        }

        // --- messages.forwardMessage (Layers 2..71) & messages.forwardMessages (Layers 2..23) ---
        if (srcName == "messages.forwardMessage" && dstName == "messages.forwardMessages")
        {
            if (fields.TryGetValue("peer", out var p))
            {
                fields["from_peer"] = p;
                fields["to_peer"] = p;
            }

            if (fields.TryGetValue("id", out var singleId) && singleId is TlInt)
            {
                fields["id"] = new TlVector([singleId], "int");
            }

            if (fields.TryGetValue("random_id", out var singleRand) && singleRand is TlLong)
            {
                fields["random_id"] = new TlVector([singleRand], "long");
            }
        }
        else if (srcName == "messages.forwardMessages" && dstName == "messages.forwardMessages" && srcSchema.Layer <= 23)
        {
            if (fields.TryGetValue("peer", out var p))
            {
                fields.TryAdd("from_peer", p);
                fields.TryAdd("to_peer", p);
            }

            if (!fields.ContainsKey("random_id") && fields.TryGetValue("id", out var idsVal) && idsVal is TlVector idVec)
            {
                var rands = new List<TlValue>(idVec.Items.Count);
                for (var i = 0; i < idVec.Items.Count; i++)
                {
                    rands.Add(new TlLong(Random.Shared.NextInt64()));
                }

                fields["random_id"] = new TlVector(rands, "long");
            }
        }

        // --- Legacy channels.* aliased to messages.* / channels.deleteParticipantHistory / channels.editBanned ---
        if (srcName.StartsWith("channels.", StringComparison.Ordinal) && dstName != srcName)
        {
            if (fields.TryGetValue("channel", out var chVal) && chVal is TlObject chObj
                && !fields.ContainsKey("peer") && dstDef.ParamsByName.ContainsKey("peer"))
            {
                var convertedPeer = ConvertInputChannelToInputPeer(chObj, srcSchema, dstSchema, transcodeValue);
                if (convertedPeer != null)
                {
                    fields["peer"] = convertedPeer;
                }
            }

            if (fields.TryGetValue("user_id", out var uidVal) && uidVal is TlObject uidObj
                && !fields.ContainsKey("participant") && dstDef.ParamsByName.ContainsKey("participant"))
            {
                var convertedPart = ConvertInputUserToInputPeer(uidObj, srcSchema, dstSchema, transcodeValue);
                if (convertedPart != null)
                {
                    fields["participant"] = convertedPart;
                }
            }

            if (srcName == "channels.kickFromChannel" && dstName == "channels.editBanned"
                && dstSchema.TryGetType("chatBannedRights", out var rightsDef))
            {
                var kicked = fields.TryGetValue("kicked", out var kv) && kv is TlBool { Value: true };
                var rf = new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["until_date"] = new TlInt(0)
                };
                if (kicked)
                {
                    rf["view_messages"] = TlBool.True;
                }

                fields["banned_rights"] = new TlObject(rightsDef, rf);
            }
        }

        // --- contacts.deleteContact -> contacts.deleteContacts ---
        if (srcName == "contacts.deleteContact" && dstName == "contacts.deleteContacts"
            && fields.TryGetValue("id", out var singleUser) && singleUser is TlObject)
        {
            fields["id"] = new TlVector([singleUser], "InputUser");
        }

        // --- contacts.getContacts (Layers 2..46: hash:string -> long) ---
        if (dstName == "contacts.getContacts" && fields.TryGetValue("hash", out var hVal) && hVal is TlString hs)
        {
            fields["hash"] = new TlLong(long.TryParse(hs.Value, out var parsed) ? parsed : 0L);
        }

        // --- messages.getAllChats -> messages.getChats ---
        if (srcName == "messages.getAllChats" && dstName == "messages.getChats")
        {
            fields["id"] = new TlVector([], "long");
        }

        // --- config historical required fields (Layers 2..143) ---
        if (dstName == "config")
        {
            fields.TryAdd("saved_gifs_limit", new TlInt(200));
            fields.TryAdd("stickers_faved_limit", new TlInt(5));
            fields.TryAdd("pinned_dialogs_count_max", new TlInt(5));
            fields.TryAdd("pinned_infolder_count_max", new TlInt(100));
            fields.TryAdd("chat_big_size", new TlInt(10));
            fields.TryAdd("broadcast_size_max", new TlInt(100));
            fields.TryAdd("disabled_features", new TlVector([], "DisabledFeature"));
        }

        // --- dcOption (Layers 2..23: hostname required) ---
        if (dstName == "dcOption" && dstDef.ParamsByName.ContainsKey("hostname")
            && !fields.ContainsKey("hostname") && fields.TryGetValue("ip_address", out var ipVal))
        {
            fields["hostname"] = ipVal;
        }

        // --- photoSize / photoCachedSize (Layers 2..126: location:FileLocation required) ---
        if (dstName is "photoSize" or "photoCachedSize"
            && dstDef.ParamsByName.ContainsKey("location")
            && !fields.ContainsKey("location"))
        {
            if (dstSchema.TryGetType("fileLocationToBeDeprecated", out var depLoc))
            {
                fields["location"] = new TlObject(depLoc, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["volume_id"] = new TlLong(0),
                    ["local_id"] = new TlInt(0),
                });
            }
            else if (dstSchema.TryGetType("fileLocation", out var oldLoc))
            {
                fields["location"] = new TlObject(oldLoc, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["dc_id"] = new TlInt(2),
                    ["volume_id"] = new TlLong(0),
                    ["local_id"] = new TlInt(0),
                    ["secret"] = new TlLong(0),
                });
            }
        }

        // --- document (Layers 18..99: single thumb:PhotoSize, Layer 18: file_name) ---
        if (dstName == "document")
        {
            if (dstDef.ParamsByName.ContainsKey("thumb") && !fields.ContainsKey("thumb"))
            {
                if (fields.TryGetValue("thumbs", out var tv) && tv is TlVector tvec && tvec.Items.Count > 0)
                {
                    fields["thumb"] = tvec.Items[0];
                }
                else if (dstSchema.TryGetType("photoSizeEmpty", out var emptyThumb))
                {
                    fields["thumb"] = new TlObject(emptyThumb, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                    {
                        ["type"] = new TlString(string.Empty)
                    });
                }
            }

            if (dstDef.ParamsByName.ContainsKey("file_name") && !fields.ContainsKey("file_name"))
            {
                var fileName = string.Empty;
                if (fields.TryGetValue("attributes", out var av) && av is TlVector avec)
                {
                    foreach (var attr in avec.Items)
                    {
                        if (attr is TlObject ao && ao.Definition.Name == "documentAttributeFilename"
                            && ao.TryGetField("file_name", out var fnv) && fnv is TlString fns)
                        {
                            fileName = fns.Value;
                            break;
                        }
                    }
                }

                fields["file_name"] = new TlString(fileName);
            }
        }

        // --- auth.sentCode (Layers 2..46) ---
        if (dstName == "auth.sentCode")
        {
            fields.TryAdd("phone_registered", TlBool.True);
            if (!fields.ContainsKey("send_call_timeout"))
            {
                fields["send_call_timeout"] = fields.TryGetValue("timeout", out var to) ? to : new TlInt(60);
            }

            fields.TryAdd("is_password", TlBool.False);
        }

        // --- auth.authorization (Layers 2..23) ---
        if (dstName == "auth.authorization")
        {
            fields.TryAdd("expires", new TlInt(0));
        }

        // --- authorization (Layers 46..71: flags:int) ---
        if (dstName == "authorization" && dstDef.ParamsByName.TryGetValue("flags", out var authFlagsP) && authFlagsP.BaseType == "int")
        {
            var f = 0;
            if (IsTruthy(fields, "current")) f |= 1;
            if (IsTruthy(fields, "official_app")) f |= 2;
            if (IsTruthy(fields, "password_pending")) f |= 4;
            fields["flags"] = new TlInt(f);
        }

        // --- updateNewChannelMessage (Layer 46: channel_pts <-> pts) ---
        if (dstName == "updateNewChannelMessage")
        {
            if (fields.TryGetValue("pts", out var pts) && !fields.ContainsKey("channel_pts"))
            {
                fields["channel_pts"] = pts;
            }

            if (fields.TryGetValue("pts_count", out var ptsc) && !fields.ContainsKey("channel_pts_count"))
            {
                fields["channel_pts_count"] = ptsc;
            }
        }

        // --- updateShortMessage / updateShortChatMessage (Layers 2..23) ---
        if (dstName == "updateShortMessage")
        {
            if (fields.TryGetValue("user_id", out var uid) && !fields.ContainsKey("from_id"))
            {
                fields["from_id"] = uid;
            }

            fields.TryAdd("seq", new TlInt(0));
        }
        else if (dstName == "updateShortChatMessage")
        {
            fields.TryAdd("seq", new TlInt(0));
        }

        // --- messageActionSetChatTheme (emoticon <-> theme:ChatTheme) ---
        if (dstName == "messageActionSetChatTheme")
        {
            if (fields.TryGetValue("theme", out var themeVal) && themeVal is TlObject themeObj
                && themeObj.TryGetField("emoticon", out var emoVal) && !fields.ContainsKey("emoticon"))
            {
                fields["emoticon"] = emoVal;
            }
            else if (fields.TryGetValue("emoticon", out var oldEmo) && !fields.ContainsKey("theme")
                && dstSchema.TryGetType("chatTheme", out var ctDef))
            {
                fields["theme"] = new TlObject(ctDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["emoticon"] = oldEmo
                });
            }
        }

        // --- messageActionGiftPremium (months <-> days) ---
        if (dstName == "messageActionGiftPremium")
        {
            if (fields.TryGetValue("days", out var dv) && dv is TlInt di && !fields.ContainsKey("months"))
            {
                fields["months"] = new TlInt(Math.Max(1, di.Value / 30));
            }
            else if (fields.TryGetValue("months", out var mv) && mv is TlInt mi && !fields.ContainsKey("days"))
            {
                fields["days"] = new TlInt(mi.Value * 30);
            }
        }

        // --- messageActionRequestedPeer (peer <-> peers) ---
        if (dstName == "messageActionRequestedPeer")
        {
            if (fields.TryGetValue("peers", out var pv) && pv is TlVector pvec && pvec.Items.Count > 0 && !fields.ContainsKey("peer"))
            {
                fields["peer"] = pvec.Items[0];
            }
            else if (fields.TryGetValue("peer", out var singleP) && !fields.ContainsKey("peers"))
            {
                fields["peers"] = new TlVector([singleP], "Peer");
            }
        }

        // --- inputMediaPoll (correct_answers: Vector<bytes> L119..222 <-> Vector<int> L223+) ---
        if (dstName == "inputMediaPoll"
            && fields.TryGetValue("correct_answers", out var caVal) && caVal is TlVector caVec
            && dstDef.ParamsByName.TryGetValue("correct_answers", out var dstCaParam))
        {
            if (caVec.ElementType == "bytes" && dstCaParam.BaseType == "int")
            {
                var optionIndexByBytes = ExtractPollOptionIndices(fields);
                var mapped = new List<TlValue>(caVec.Items.Count);
                foreach (var item in caVec.Items)
                {
                    if (item is TlBytes tb)
                    {
                        var key = Convert.ToHexString(tb.Value);
                        mapped.Add(new TlInt(optionIndexByBytes.TryGetValue(key, out var idx) ? idx : 0));
                    }
                }

                fields["correct_answers"] = new TlVector(mapped, "int");
            }
            else if (caVec.ElementType == "int" && dstCaParam.BaseType == "bytes")
            {
                var optionsByIndex = ExtractPollOptionBytes(fields);
                var mapped = new List<TlValue>(caVec.Items.Count);
                foreach (var item in caVec.Items)
                {
                    if (item is TlInt ti && ti.Value >= 0 && ti.Value < optionsByIndex.Count)
                    {
                        mapped.Add(new TlBytes(optionsByIndex[ti.Value]));
                    }
                }

                fields["correct_answers"] = new TlVector(mapped, "bytes");
            }
        }

        // --- peerNotifySettings (sound:string L2..139 <-> ios_sound/android_sound/other_sound:NotificationSound L140+) ---
        if (dstName == "peerNotifySettings")
        {
            if (dstDef.ParamsByName.ContainsKey("sound") && !fields.ContainsKey("sound"))
            {
                var sound = ExtractSoundString(fields);
                fields["sound"] = new TlString(sound);
            }

            if (dstDef.ParamsByName.ContainsKey("events_mask") && !fields.ContainsKey("events_mask"))
            {
                fields["events_mask"] = new TlInt(1);
            }
        }

        // --- inputPeerNotifySettings (sound:string L2..139 -> sound:NotificationSound L140+) ---
        if (dstName == "inputPeerNotifySettings"
            && fields.TryGetValue("sound", out var inSound) && inSound is TlString sSound
            && dstDef.ParamsByName.TryGetValue("sound", out var dstSoundParam)
            && dstSoundParam.BaseType == "NotificationSound")
        {
            fields["sound"] = BuildNotificationSound(sSound.Value, dstSchema);
        }

        // --- channelFull / chatFull / userFull ---
        if (dstName == "channelFull")
        {
            fields.TryAdd("unread_important_count", new TlInt(0));
        }

        // --- botVerification / botVerifierSettings / bots.setCustomVerification (TextWithEntities L230+ <-> string L<=229) ---
        if (dstName == "botVerification")
        {
            AdaptTextWithEntitiesStringField(fields, "description", dstDef, dstSchema);
        }
        else if (dstName is "botVerifierSettings" or "bots.setCustomVerification")
        {
            AdaptTextWithEntitiesStringField(fields, "custom_description", dstDef, dstSchema);
        }

        // --- messages.composeMessageWithAI (change_tone:string L224 <-> tone:InputAiComposeTone L225+) ---
        if (dstName == "messages.composeMessageWithAI")
        {
            if (fields.TryGetValue("change_tone", out var changeToneVal) && changeToneVal is TlString ctStr
                && !fields.ContainsKey("tone")
                && dstDef.ParamsByName.TryGetValue("tone", out var dstToneParam)
                && dstToneParam.BaseType == "InputAiComposeTone"
                && dstSchema.TryGetType("inputAiComposeToneDefault", out var toneDef))
            {
                fields["tone"] = new TlObject(toneDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["tone"] = ctStr
                });
            }
            else if (fields.TryGetValue("tone", out var toneVal) && toneVal is TlObject toneObj
                && !fields.ContainsKey("change_tone")
                && dstDef.ParamsByName.TryGetValue("change_tone", out var dstCtParam)
                && dstCtParam.BaseType == "string"
                && toneObj.TryGetField("tone", out var innerTone) && innerTone is TlString innerToneStr)
            {
                fields["change_tone"] = innerToneStr;
            }
        }

        // --- pageListOrderedItemBlocks / pageListOrderedItemText (num: required string L<=226 <-> optional flags.2?string L227+) ---
        if (dstName is "pageListOrderedItemBlocks" or "pageListOrderedItemText"
            && dstDef.ParamsByName.TryGetValue("num", out var numParam)
            && !numParam.IsOptional
            && !fields.ContainsKey("num"))
        {
            fields["num"] = new TlString(string.Empty);
        }

        return fields;
    }

    /// <summary>
    /// Adapts RPC responses when the return type itself changed between Canonical Layer 237 and client Layer L.
    /// Returns true if an adaptation was applied.
    /// </summary>
    public bool TryAdaptRpcResponse(
        string clientMethodName,
        string clientReturnType,
        TlValue canonicalValue,
        TlLayerSchema canonicalSchema,
        TlLayerSchema clientSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue,
        [NotNullWhen(true)] out TlValue? adapted)
    {
        if (clientMethodName == "messages.setWebViewResult" && clientReturnType == "Bool" &&
            canonicalValue is TlObject { Definition.Name: "webViewMessageSent" })
        {
            adapted = TlBool.True;
            return true;
        }

        // 1a. Canonical Layer 237 channels.joinChannel & messages.importChatInvite returns messages.ChatInviteJoinResult;
        //     Client Layer <= 225 expects Updates -> unwrap messages.chatInviteJoinResultOk.updates
        if (clientReturnType == "Updates"
            && canonicalValue is TlObject joinResObj
            && joinResObj.Definition.ReturnType == "messages.ChatInviteJoinResult")
        {
            if (joinResObj.Definition.Name == "messages.chatInviteJoinResultOk"
                && joinResObj.TryGetField("updates", out var innerUpdates))
            {
                adapted = transcodeValue(innerUpdates, canonicalSchema, clientSchema, "Updates", false, false, clientMethodName, "result");
                return adapted != null;
            }

            if (clientSchema.TryGetType("updates", out var emptyUpdatesDef))
            {
                var usersNode = joinResObj.TryGetField("users", out var uv)
                    ? transcodeValue(uv, canonicalSchema, clientSchema, "User", true, false, "updates", "users") ?? new TlVector([], "User")
                    : new TlVector([], "User");
                adapted = new TlObject(emptyUpdatesDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["updates"] = new TlVector([], "Update"),
                    ["users"] = usersNode,
                    ["chats"] = new TlVector([], "Chat"),
                    ["date"] = new TlInt(0),
                    ["seq"] = new TlInt(0),
                });
                return true;
            }
        }

        // 1b. Forward guard: Updates -> messages.chatInviteJoinResultOk(updates) when canonical value is Updates
        if (clientReturnType == "messages.ChatInviteJoinResult"
            && canonicalValue is TlObject nonJoinResObj
            && nonJoinResObj.Definition.ReturnType != "messages.ChatInviteJoinResult"
            && clientSchema.TryGetType("messages.chatInviteJoinResultOk", out var joinOkDef))
        {
            var transcodedUpdates = transcodeValue(canonicalValue, canonicalSchema, clientSchema, "Updates", false, false, "messages.chatInviteJoinResultOk", "updates");
            if (transcodedUpdates != null)
            {
                adapted = new TlObject(joinOkDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["updates"] = transcodedUpdates
                });
                return true;
            }
        }

        // 2. Layer 2..135 users.getFullUser: users.userFull(full_user, chats, users) -> UserFull (with embedded user + link)
        if (clientMethodName == "users.getFullUser"
            && clientReturnType == "UserFull"
            && canonicalValue is TlObject usersFullObj
            && usersFullObj.Definition.Name == "users.userFull"
            && usersFullObj.TryGetField("full_user", out var fullUserVal) && fullUserVal is TlObject fullUserObj)
        {
            var patchedFields = new Dictionary<string, TlValue>(fullUserObj.Fields, StringComparer.Ordinal);
            TlObject? matchedUser = null;
            if (usersFullObj.TryGetField("users", out var uv) && uv is TlVector uvec)
            {
                long targetId = fullUserObj.TryGetField("id", out var idv) && idv is TlLong idl ? idl.Value : 0;
                foreach (var item in uvec.Items)
                {
                    if (item is TlObject uo && uo.TryGetField("id", out var uidv) && uidv is TlLong uidl && uidl.Value == targetId)
                    {
                        matchedUser = uo;
                        break;
                    }
                }

                matchedUser ??= uvec.Items.OfType<TlObject>().FirstOrDefault();
            }

            if (matchedUser != null)
            {
                patchedFields["user"] = matchedUser;
                if (clientSchema.TryGetType("userFull", out var dstUfDef) && dstUfDef.ParamsByName.ContainsKey("link"))
                {
                    patchedFields["link"] = BuildContactsLink(matchedUser, canonicalSchema, clientSchema, transcodeValue);
                }
            }

            if (clientSchema.TryGetType("userFull", out var dstUfDef2))
            {
                if (dstUfDef2.ParamsByName.ContainsKey("real_first_name"))
                {
                    patchedFields.TryAdd("real_first_name", matchedUser?.TryGetField("first_name", out var fn) == true ? fn : new TlString(string.Empty));
                }

                if (dstUfDef2.ParamsByName.ContainsKey("real_last_name"))
                {
                    patchedFields.TryAdd("real_last_name", matchedUser?.TryGetField("last_name", out var ln) == true ? ln : new TlString(string.Empty));
                }
            }

            var augmented = new TlObject(fullUserObj.Definition, patchedFields);
            adapted = transcodeValue(augmented, canonicalSchema, clientSchema, "UserFull", false, false, "users.getFullUser", "result");
            return adapted != null;
        }

        // 3. Layer 108..147 help.getAppConfig: help.appConfig(hash, config:JSONValue) -> JSONValue
        if (clientMethodName == "help.getAppConfig"
            && clientReturnType == "JSONValue"
            && canonicalValue is TlObject appCfgObj)
        {
            if (appCfgObj.TryGetField("config", out var cfgJson))
            {
                adapted = transcodeValue(cfgJson, canonicalSchema, clientSchema, "JSONValue", false, false, "help.getAppConfig", "config");
                return adapted != null;
            }

            if (clientSchema.TryGetType("jsonObject", out var jsonObjDef))
            {
                adapted = new TlObject(jsonObjDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
                {
                    ["value"] = new TlVector([], "JSONObjectValue")
                });
                return true;
            }
        }

        // 4. Layer 23 contacts.resolveUsername: contacts.resolvedPeer -> User
        if (clientMethodName == "contacts.resolveUsername"
            && clientReturnType == "User"
            && canonicalValue is TlObject resPeer
            && resPeer.TryGetField("users", out var resUsers) && resUsers is TlVector resVec
            && resVec.Items.Count > 0)
        {
            adapted = transcodeValue(resVec.Items[0], canonicalSchema, clientSchema, "User", false, false, "contacts.resolveUsername", "user");
            return adapted != null;
        }

        // 5. Layer 2..23 messages.sendMessage -> messages.SentMessage
        if (clientReturnType == "messages.SentMessage" && clientSchema.TryGetType("messages.sentMessage", out var sentMsgDef))
        {
            var (msgId, date, pts, seq, _, _, _) = ExtractFromUpdates(canonicalValue);
            var f = new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["id"] = new TlInt(msgId),
                ["date"] = new TlInt(date),
                ["pts"] = new TlInt(pts),
                ["seq"] = new TlInt(seq),
            };
            adapted = new TlObject(sentMsgDef, f);
            return true;
        }

        // 6. Layer 2..23 messages.sendMedia / chat edits -> messages.StatedMessage
        if (clientReturnType == "messages.StatedMessage" && clientSchema.TryGetType("messages.statedMessage", out var statedMsgDef))
        {
            var (msgId, date, pts, seq, firstMsg, chats, users) = ExtractFromUpdates(canonicalValue);
            var messageNode = firstMsg != null
                ? transcodeValue(firstMsg, canonicalSchema, clientSchema, "Message", false, false, "messages.statedMessage", "message")
                : BuildMinimalEmptyMessage(msgId, clientSchema);
            var chatsNode = transcodeValue(new TlVector(chats, "Chat"), canonicalSchema, clientSchema, "Chat", true, false, "messages.statedMessage", "chats")
                ?? new TlVector([], "Chat");
            var usersNode = transcodeValue(new TlVector(users, "User"), canonicalSchema, clientSchema, "User", true, false, "messages.statedMessage", "users")
                ?? new TlVector([], "User");
            adapted = new TlObject(statedMsgDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["message"] = messageNode!,
                ["chats"] = chatsNode,
                ["users"] = usersNode,
                ["pts"] = new TlInt(pts),
                ["seq"] = new TlInt(seq),
            });
            return true;
        }

        // 7. Layer 2..23 messages.forwardMessages -> messages.StatedMessages
        if (clientReturnType == "messages.StatedMessages" && clientSchema.TryGetType("messages.statedMessages", out var statedMsgsDef))
        {
            var (_, _, pts, seq, firstMsg, chats, users) = ExtractFromUpdates(canonicalValue);
            var msgsList = firstMsg != null ? new List<TlValue> { firstMsg } : new List<TlValue>();
            adapted = new TlObject(statedMsgsDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["messages"] = transcodeValue(new TlVector(msgsList, "Message"), canonicalSchema, clientSchema, "Message", true, false, "messages.statedMessages", "messages") ?? new TlVector([], "Message"),
                ["chats"] = transcodeValue(new TlVector(chats, "Chat"), canonicalSchema, clientSchema, "Chat", true, false, "messages.statedMessages", "chats") ?? new TlVector([], "Chat"),
                ["users"] = transcodeValue(new TlVector(users, "User"), canonicalSchema, clientSchema, "User", true, false, "messages.statedMessages", "users") ?? new TlVector([], "User"),
                ["pts"] = new TlInt(pts),
                ["seq"] = new TlInt(seq),
            });
            return true;
        }

        // 8. Layer 2..89 contacts.deleteContact -> contacts.Link
        if (clientReturnType == "contacts.Link" && clientSchema.TryGetType("contacts.link", out _))
        {
            var (_, _, _, _, _, _, users) = ExtractFromUpdates(canonicalValue);
            var u = users.OfType<TlObject>().FirstOrDefault();
            adapted = BuildContactsLink(u, canonicalSchema, clientSchema, transcodeValue);
            return true;
        }

        // 9. Layer 46..71 help.getTermsOfService -> help.TermsOfService
        if (clientReturnType == "help.TermsOfService" && clientSchema.TryGetType("help.termsOfService", out var tosDef))
        {
            var text = string.Empty;
            if (canonicalValue is TlObject tosUpd && tosUpd.TryGetField("terms_of_service", out var tosObjVal)
                && tosObjVal is TlObject tosObj && tosObj.TryGetField("text", out var tv) && tv is TlString ts)
            {
                text = ts.Value;
            }

            adapted = new TlObject(tosDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["text"] = new TlString(text)
            });
            return true;
        }

        // 10. Layer 226 account.toggleWebBrowserSettingsException: Updates -> Bool
        if (clientMethodName == "account.toggleWebBrowserSettingsException"
            && clientReturnType == "Bool"
            && canonicalValue is not TlBool)
        {
            adapted = TlBool.True;
            return true;
        }

        adapted = null;
        return false;
    }

    private TlObject DowngradeModernUserToLegacyUser(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var isDeleted = IsTruthy(src.Fields, "deleted");
        var isSelf = IsTruthy(src.Fields, "self");
        var isContact = IsTruthy(src.Fields, "contact");

        string targetName;
        if (isDeleted && dstSchema.TryGetType("userDeleted", out _)) targetName = "userDeleted";
        else if (isSelf && dstSchema.TryGetType("userSelf", out _)) targetName = "userSelf";
        else if (isContact && dstSchema.TryGetType("userContact", out _)) targetName = "userContact";
        else if (dstSchema.TryGetType("userForeign", out _)) targetName = "userForeign";
        else targetName = "userEmpty";

        var dstDef = dstSchema.TypesByName[targetName];
        return RemapFieldsDirect(src, srcSchema, dstSchema, dstDef, transcodeValue);
    }

    private TlObject UpgradeLegacyUserToModernUser(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        TlDefinition modernUserDef,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var obj = RemapFieldsDirect(src, srcSchema, dstSchema, modernUserDef, transcodeValue);
        switch (src.Definition.Name)
        {
            case "userSelf":
                obj.Fields["self"] = TlBool.True;
                break;
            case "userContact":
                obj.Fields["contact"] = TlBool.True;
                break;
            case "userDeleted":
                obj.Fields["deleted"] = TlBool.True;
                break;
        }

        return obj;
    }

    private TlObject ConvertUnifiedKeyboardButtonToLegacy(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var typeObj = src.TryGetField("type", out var tv) ? tv as TlObject : null;
        var targetName = typeObj != null && UnifiedToLegacyButtonTypeMap.TryGetValue(typeObj.Definition.Name, out var mapped)
            && dstSchema.TryGetType(mapped, out _)
                ? mapped
                : "keyboardButton";

        var dstDef = dstSchema.TypesByName[targetName];
        var merged = new Dictionary<string, TlValue>(src.Fields, StringComparer.Ordinal);
        merged.Remove("type");
        if (typeObj != null)
        {
            foreach (var kvp in typeObj.Fields)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        var syntheticSrc = new TlObject(src.Definition, merged);
        return RemapFieldsDirect(syntheticSrc, srcSchema, dstSchema, dstDef, transcodeValue);
    }

    private TlObject ConvertLegacyKeyboardButtonToUnified(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        TlDefinition unifiedKbDef,
        TlDefinition btnTypeDef,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var typeObj = RemapFieldsDirect(src, srcSchema, dstSchema, btnTypeDef, transcodeValue);
        var kbObj = RemapFieldsDirect(src, srcSchema, dstSchema, unifiedKbDef, transcodeValue);
        kbObj.Fields["type"] = typeObj;
        return kbObj;
    }

    private TlObject ConvertUnifiedInlineButtonToLegacy(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var typeObj = src.TryGetField("type", out var tv) ? tv as TlObject : null;
        string targetName;
        if (typeObj != null && UnifiedToLegacyInlineButtonTypeMap.TryGetValue(typeObj.Definition.Name, out var mapped)
            && dstSchema.TryGetType(mapped, out _))
        {
            targetName = mapped;
        }
        else if (typeObj?.Definition.Name == "inlineButtonTypeDisabled"
            && dstSchema.TryGetType("keyboardButtonCallback", out _))
        {
            // Degrade Layer 229+ disabled inline buttons cleanly to empty-data callback button on Layers 62..228
            targetName = "keyboardButtonCallback";
        }
        else if (dstSchema.TryGetType("keyboardButton", out _))
        {
            targetName = "keyboardButton";
        }
        else
        {
            targetName = "keyboardButtonCallback";
        }

        var dstDef = dstSchema.TypesByName[targetName];
        var merged = new Dictionary<string, TlValue>(src.Fields, StringComparer.Ordinal);
        merged.Remove("type");
        if (typeObj != null)
        {
            foreach (var kvp in typeObj.Fields)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        var syntheticSrc = new TlObject(src.Definition, merged);
        return RemapFieldsDirect(syntheticSrc, srcSchema, dstSchema, dstDef, transcodeValue);
    }

    private TlObject ConvertLegacyInlineButtonToUnified(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        TlDefinition unifiedInlineKbDef,
        TlDefinition inlineTypeDef,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var typeObj = RemapFieldsDirect(src, srcSchema, dstSchema, inlineTypeDef, transcodeValue);
        var kbObj = RemapFieldsDirect(src, srcSchema, dstSchema, unifiedInlineKbDef, transcodeValue);
        kbObj.Fields["type"] = typeObj;
        return kbObj;
    }

    private TlObject ConvertRowToInlineRow(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        TlDefinition inlineRowDef,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var outBtns = new List<TlValue>();
        if (src.TryGetField("buttons", out var bv) && bv is TlVector bvec)
        {
            foreach (var btn in bvec.Items)
            {
                var converted = transcodeValue(btn, srcSchema, dstSchema, "KeyboardInlineButton", false, false, "keyboardInlineButtonRow", "buttons");
                if (converted != null)
                {
                    outBtns.Add(converted);
                }
            }
        }

        return new TlObject(inlineRowDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
        {
            ["buttons"] = new TlVector(outBtns, "KeyboardInlineButton")
        });
    }

    private TlObject ConvertInlineRowToLegacyRow(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        TlDefinition legacyRowDef,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var outBtns = new List<TlValue>();
        if (src.TryGetField("buttons", out var bv) && bv is TlVector bvec)
        {
            foreach (var btn in bvec.Items)
            {
                var converted = transcodeValue(btn, srcSchema, dstSchema, "KeyboardButton", false, false, "keyboardButtonRow", "buttons");
                if (converted != null)
                {
                    outBtns.Add(converted);
                }
            }
        }

        return new TlObject(legacyRowDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
        {
            ["buttons"] = new TlVector(outBtns, "KeyboardButton")
        });
    }

    private TlObject? ConvertInputChannelToInputPeer(
        TlObject chObj,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        if (chObj.Definition.Name == "inputChannel" && dstSchema.TryGetType("inputPeerChannel", out var ipcDef))
        {
            return RemapFieldsDirect(chObj, srcSchema, dstSchema, ipcDef, transcodeValue);
        }

        if (chObj.Definition.Name == "inputChannelFromMessage" && dstSchema.TryGetType("inputPeerChannelFromMessage", out var ipcfmDef))
        {
            return RemapFieldsDirect(chObj, srcSchema, dstSchema, ipcfmDef, transcodeValue);
        }

        return dstSchema.TryGetType("inputPeerEmpty", out var emptyDef)
            ? new TlObject(emptyDef, new Dictionary<string, TlValue>())
            : null;
    }

    private TlObject? ConvertInputUserToInputPeer(
        TlObject userObj,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        if (userObj.Definition.Name == "inputUserSelf" && dstSchema.TryGetType("inputPeerSelf", out var selfDef))
        {
            return new TlObject(selfDef, new Dictionary<string, TlValue>());
        }

        if (userObj.Definition.Name == "inputUser" && dstSchema.TryGetType("inputPeerUser", out var ipuDef))
        {
            return RemapFieldsDirect(userObj, srcSchema, dstSchema, ipuDef, transcodeValue);
        }

        if (userObj.Definition.Name == "inputUserFromMessage" && dstSchema.TryGetType("inputPeerUserFromMessage", out var ipufmDef))
        {
            return RemapFieldsDirect(userObj, srcSchema, dstSchema, ipufmDef, transcodeValue);
        }

        return dstSchema.TryGetType("inputPeerEmpty", out var emptyDef)
            ? new TlObject(emptyDef, new Dictionary<string, TlValue>())
            : null;
    }

    private TlObject BuildContactsLink(
        TlObject? canonicalUser,
        TlLayerSchema canonicalSchema,
        TlLayerSchema clientSchema,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var linkDef = clientSchema.TypesByName["contacts.link"];
        var f = new Dictionary<string, TlValue>(StringComparer.Ordinal);
        if (clientSchema.TryGetType("contactLinkUnknown", out var clu))
        {
            f["my_link"] = new TlObject(clu, new Dictionary<string, TlValue>());
            f["foreign_link"] = new TlObject(clu, new Dictionary<string, TlValue>());
        }
        else
        {
            if (clientSchema.TryGetType("contacts.myLinkEmpty", out var mle))
            {
                f["my_link"] = new TlObject(mle, new Dictionary<string, TlValue>());
            }

            if (clientSchema.TryGetType("contacts.foreignLinkUnknown", out var flu))
            {
                f["foreign_link"] = new TlObject(flu, new Dictionary<string, TlValue>());
            }
        }

        if (canonicalUser != null)
        {
            var u = transcodeValue(canonicalUser, canonicalSchema, clientSchema, "User", false, false, "contacts.link", "user");
            if (u != null)
            {
                f["user"] = u;
            }
        }

        if (!f.ContainsKey("user") && clientSchema.TryGetType("userEmpty", out var ue))
        {
            f["user"] = new TlObject(ue, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["id"] = ue.ParamsByName["id"].BaseType == "long" ? new TlLong(0) : new TlInt(0)
            });
        }

        return new TlObject(linkDef, f);
    }

    private static (int MsgId, int Date, int Pts, int Seq, TlObject? FirstMessage, List<TlValue> Chats, List<TlValue> Users) ExtractFromUpdates(TlValue val)
    {
        if (val is not TlObject obj)
        {
            return (0, 0, 0, 0, null, [], []);
        }

        if (obj.Definition.Name == "updateShortSentMessage")
        {
            var id = obj.TryGetField("id", out var iv) && iv is TlInt ii ? ii.Value : 0;
            var date = obj.TryGetField("date", out var dv) && dv is TlInt di ? di.Value : 0;
            var pts = obj.TryGetField("pts", out var pv) && pv is TlInt pi ? pi.Value : 0;
            return (id, date, pts, 0, null, [], []);
        }

        var chats = obj.TryGetField("chats", out var cv) && cv is TlVector cvec ? cvec.Items : [];
        var users = obj.TryGetField("users", out var uv) && uv is TlVector uvec ? uvec.Items : [];
        var seqVal = obj.TryGetField("seq", out var sv) && sv is TlInt si ? si.Value : 0;
        var dateVal = obj.TryGetField("date", out var dtv) && dtv is TlInt dti ? dti.Value : 0;
        var msgIdVal = 0;
        var ptsVal = 0;
        TlObject? firstMsg = null;

        if (obj.TryGetField("updates", out var upv) && upv is TlVector upVec)
        {
            foreach (var item in upVec.Items.OfType<TlObject>())
            {
                if (item.Definition.Name == "updateMessageID" && item.TryGetField("id", out var mid) && mid is TlInt midi)
                {
                    msgIdVal = midi.Value;
                }

                if (item.TryGetField("pts", out var upPts) && upPts is TlInt upPtsI)
                {
                    ptsVal = upPtsI.Value;
                }

                if (firstMsg == null && item.TryGetField("message", out var mv) && mv is TlObject mo)
                {
                    firstMsg = mo;
                    if (msgIdVal == 0 && mo.TryGetField("id", out var mid2) && mid2 is TlInt mid2i)
                    {
                        msgIdVal = mid2i.Value;
                    }

                    if (dateVal == 0 && mo.TryGetField("date", out var md) && md is TlInt mdi)
                    {
                        dateVal = mdi.Value;
                    }
                }
            }
        }

        return (msgIdVal, dateVal, ptsVal, seqVal, firstMsg, chats, users);
    }

    private static TlObject BuildMinimalEmptyMessage(int msgId, TlLayerSchema schema)
    {
        var def = schema.TypesByName["messageEmpty"];
        return new TlObject(def, new Dictionary<string, TlValue>(StringComparer.Ordinal)
        {
            ["id"] = new TlInt(msgId)
        });
    }

    private TlObject RemapFieldsDirect(
        TlObject src,
        TlLayerSchema srcSchema,
        TlLayerSchema dstSchema,
        TlDefinition dstDef,
        Func<TlValue, TlLayerSchema, TlLayerSchema, string, bool, bool, string, string, TlValue?> transcodeValue)
    {
        var outFields = new Dictionary<string, TlValue>(dstDef.Params.Length, StringComparer.Ordinal);
        foreach (var p in dstDef.Params)
        {
            if (p.IsFlagsMask)
            {
                continue;
            }

            if (src.Fields.TryGetValue(p.Name, out var sv))
            {
                var converted = transcodeValue(sv, srcSchema, dstSchema, p.BaseType, p.IsVector, p.IsBareVector, dstDef.Name, p.Name);
                if (converted != null)
                {
                    outFields[p.Name] = converted;
                }
            }
            else if (!p.IsOptional)
            {
                var defVal = BuildDefaultValue(p, dstSchema);
                if (defVal != null)
                {
                    outFields[p.Name] = defVal;
                }
            }
        }

        return new TlObject(dstDef, outFields);
    }

    public TlValue? BuildDefaultValue(TlParam p, TlLayerSchema dstSchema)
    {
        if (p.IsVector)
        {
            return new TlVector([], p.BaseType, p.IsBareVector);
        }

        return p.BaseType switch
        {
            "int" => new TlInt(0),
            "long" => new TlLong(0L),
            "double" => new TlDouble(0.0),
            "string" => new TlString(string.Empty),
            "bytes" => new TlBytes([]),
            "int128" => new TlInt128(new byte[16]),
            "int256" => new TlInt256(new byte[32]),
            "Bool" => TlBool.False,
            "true" => TlBool.True,
            _ => BuildDefaultBoxedObject(p.BaseType, dstSchema)
        };
    }

    public TlObject? BuildDefaultBoxedObject(string boxedTypeName, TlLayerSchema dstSchema, int depth = 0)
    {
        if (depth > 8)
        {
            return null;
        }

        // Prefer canonical Empty/Default/None/Unknown constructors first
        var candidates = dstSchema.GetConstructorsForType(boxedTypeName);
        if (candidates.Length == 0)
        {
            return null;
        }

        TlDefinition? chosen = null;
        foreach (var c in candidates)
        {
            if (c.Name.EndsWith("Empty", StringComparison.Ordinal)
                || c.Name.EndsWith("Default", StringComparison.Ordinal)
                || c.Name.EndsWith("None", StringComparison.Ordinal)
                || c.Name.EndsWith("Unknown", StringComparison.Ordinal))
            {
                chosen = c;
                break;
            }
        }

        chosen ??= candidates.OrderBy(c => c.Params.Count(p => !p.IsOptional && !p.IsFlagsMask)).First();

        var fields = new Dictionary<string, TlValue>(StringComparer.Ordinal);
        foreach (var prm in chosen.Params)
        {
            if (prm.IsFlagsMask || prm.IsOptional)
            {
                continue;
            }

            if (prm.IsVector)
            {
                fields[prm.Name] = new TlVector([], prm.BaseType, prm.IsBareVector);
                continue;
            }

            var v = prm.BaseType switch
            {
                "int" => (TlValue)new TlInt(0),
                "long" => new TlLong(0L),
                "double" => new TlDouble(0.0),
                "string" => new TlString(string.Empty),
                "bytes" => new TlBytes([]),
                "int128" => new TlInt128(new byte[16]),
                "int256" => new TlInt256(new byte[32]),
                "Bool" => TlBool.False,
                "true" => TlBool.True,
                _ => BuildDefaultBoxedObject(prm.BaseType, dstSchema, depth + 1)
            };

            if (v == null)
            {
                return null;
            }

            fields[prm.Name] = v;
        }

        return new TlObject(chosen, fields);
    }

    private static bool IsTruthy(Dictionary<string, TlValue> fields, string name)
        => fields.TryGetValue(name, out var v) && v is TlBool { Value: true };

    private static void AdaptTextWithEntitiesStringField(
        Dictionary<string, TlValue> fields,
        string fieldName,
        TlDefinition dstDef,
        TlLayerSchema dstSchema)
    {
        if (!fields.TryGetValue(fieldName, out var val)
            || !dstDef.ParamsByName.TryGetValue(fieldName, out var targetParam))
        {
            return;
        }

        if (targetParam.BaseType == "string" && val is TlObject tweObj)
        {
            fields[fieldName] = tweObj.TryGetField("text", out var tv) && tv is TlString ts
                ? ts
                : new TlString(string.Empty);
        }
        else if (targetParam.BaseType == "TextWithEntities" && val is TlString strVal
            && dstSchema.TryGetType("textWithEntities", out var tweDef))
        {
            fields[fieldName] = new TlObject(tweDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["text"] = strVal,
                ["entities"] = new TlVector([], "MessageEntity")
            });
        }
    }

    private static Dictionary<string, int> ExtractPollOptionIndices(Dictionary<string, TlValue> fields)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (fields.TryGetValue("poll", out var pv) && pv is TlObject pollObj
            && pollObj.TryGetField("answers", out var av) && av is TlVector avec)
        {
            for (var i = 0; i < avec.Items.Count; i++)
            {
                if (avec.Items[i] is TlObject ans && ans.TryGetField("option", out var ov) && ov is TlBytes ob)
                {
                    map[Convert.ToHexString(ob.Value)] = i;
                }
            }
        }

        return map;
    }

    private static List<byte[]> ExtractPollOptionBytes(Dictionary<string, TlValue> fields)
    {
        var list = new List<byte[]>();
        if (fields.TryGetValue("poll", out var pv) && pv is TlObject pollObj
            && pollObj.TryGetField("answers", out var av) && av is TlVector avec)
        {
            foreach (var item in avec.Items)
            {
                if (item is TlObject ans && ans.TryGetField("option", out var ov) && ov is TlBytes ob)
                {
                    list.Add(ob.Value);
                }
            }
        }

        return list;
    }

    private static string ExtractSoundString(Dictionary<string, TlValue> fields)
    {
        foreach (var k in new[] { "other_sound", "android_sound", "ios_sound" })
        {
            if (fields.TryGetValue(k, out var sv) && sv is TlObject so)
            {
                return so.Definition.Name switch
                {
                    "notificationSoundNone" => string.Empty,
                    "notificationSoundLocal" when so.TryGetField("data", out var dv) && dv is TlString ds => ds.Value,
                    _ => "default"
                };
            }
        }

        return "default";
    }

    private static TlObject BuildNotificationSound(string sound, TlLayerSchema dstSchema)
    {
        if (string.IsNullOrEmpty(sound) && dstSchema.TryGetType("notificationSoundNone", out var noneDef))
        {
            return new TlObject(noneDef, new Dictionary<string, TlValue>());
        }

        if (sound.Equals("default", StringComparison.OrdinalIgnoreCase) && dstSchema.TryGetType("notificationSoundDefault", out var defDef))
        {
            return new TlObject(defDef, new Dictionary<string, TlValue>());
        }

        if (dstSchema.TryGetType("notificationSoundLocal", out var localDef))
        {
            return new TlObject(localDef, new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["title"] = new TlString(sound),
                ["data"] = new TlString(sound)
            });
        }

        return new TlObject(dstSchema.TypesByName["notificationSoundDefault"], new Dictionary<string, TlValue>());
    }
}
