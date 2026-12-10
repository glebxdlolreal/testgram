namespace MyTelegram.Schema.Serializer;

/// <summary>
/// Deserializes legacy TL payloads (Layer &lt;= 228 / Layer 224) whose wire layout changed
/// incompatibly in Layer 229–237 (most notably the Layer 229 split of <c>replyInlineMarkup</c>
/// and <c>KeyboardButton</c> into <c>KeyboardInlineButton</c>/<c>IInlineButtonType</c> and
/// unified <c>TKeyboardButton</c>/<c>IButtonType</c>, plus <c>TBotCommand</c>,
/// <c>TBotVerification</c>, <c>TBotVerifierSettings</c>, and <c>TUpdateBotChatInviteRequester</c>)
/// transparently into genuine Layer 237 objects so persisted MongoDB blobs keep loading.
/// </summary>
internal static class LegacyTlDeserializers
{
    private const uint VectorConstructorId = 0x1cb5c415;
    private const uint KeyboardButtonRowConstructorId = 0x77608b83;
    private const uint KeyboardInlineButtonRowConstructorId = 0x19420af6;
    private const uint KeyboardInlineButtonL237ConstructorId = 0x11c1a322;

    public static void RegisterAll(Action<uint, Type, LegacyTlDeserializer> register)
    {
        // Legacy replyInlineMarkup#48a30254 (L62..L228) -> L237 TReplyInlineMarkup
        register(0x48a30254, typeof(TReplyInlineMarkup), DeserializeReplyInlineMarkupLegacy);

        // Legacy reply keyboard buttons (L222..L228 with style flag + L46..L221 without style)
        // -> L237 TKeyboardButton (IKeyboardButton)
        register(0x7d170cff, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonDefault(ref b, hasStyleFlags: true));
        register(0xa2fa4880, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonDefault(ref b, hasStyleFlags: false));

        register(0x417efd8f, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonSimpleReply(ref b, hasStyleFlags: true, new TButtonTypeRequestPhone()));
        register(0xb16a6c29, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonSimpleReply(ref b, hasStyleFlags: false, new TButtonTypeRequestPhone()));

        register(0xaa40f94d, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonSimpleReply(ref b, hasStyleFlags: true, new TButtonTypeRequestGeoLocation()));
        register(0xfc796b3f, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonSimpleReply(ref b, hasStyleFlags: false, new TButtonTypeRequestGeoLocation()));

        register(0x7a11d782, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonRequestPoll(ref b, hasStyleFlags: true));
        register(0xbbc7515d, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonRequestPoll(ref b, hasStyleFlags: false));

        register(0xe15c4370, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonSimpleWebView(ref b, hasStyleFlags: true));
        register(0xa0c0505c, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonSimpleWebView(ref b, hasStyleFlags: false));

        register(0x5b0f15f5, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonRequestPeer(ref b, hasStyleFlags: true));
        register(0x53d7bfd8, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeButtonRequestPeer(ref b, hasStyleFlags: false));

        register(0x02b78156, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInputButtonRequestPeer(ref b, hasStyleFlags: true));
        register(0xc9662d05, typeof(TKeyboardButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInputButtonRequestPeer(ref b, hasStyleFlags: false));

        // Legacy inline keyboard buttons (L222..L228 with style flag + L62..L221 without style)
        // -> L237 TKeyboardInlineButton (IKeyboardInlineButton)
        register(0xd80c25ec, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineUrl(ref b, hasStyleFlags: true));
        register(0x258aff05, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineUrl(ref b, hasStyleFlags: false));

        register(0xe62bc960, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineCallback(ref b, hasStyleFlags: true));
        register(0x35bbdb6b, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineCallback(ref b, hasStyleFlags: false));

        register(0x991399fc, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineSwitchInline(ref b, hasStyleFlags: true));
        register(0x93b9fbb5, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineSwitchInline(ref b, hasStyleFlags: false));

        register(0x89c590f9, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineSimple(ref b, hasStyleFlags: true, new TInlineButtonTypeGame()));
        register(0x50f41ccf, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineSimple(ref b, hasStyleFlags: false, new TInlineButtonTypeGame()));

        register(0x3fa53905, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineSimple(ref b, hasStyleFlags: true, new TInlineButtonTypeBuy()));
        register(0xafd93fbb, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineSimple(ref b, hasStyleFlags: false, new TInlineButtonTypeBuy()));

        register(0xf51006f9, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineUrlAuth(ref b, hasStyleFlags: true));
        register(0x10b78d29, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineUrlAuth(ref b, hasStyleFlags: false));

        register(0xc0fd5d09, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineUserProfile(ref b, hasStyleFlags: true));
        register(0x308660c1, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineUserProfile(ref b, hasStyleFlags: false));

        register(0xe846b1a0, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineWebView(ref b, hasStyleFlags: true));
        register(0x13767230, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineWebView(ref b, hasStyleFlags: false));

        register(0xbcc4af10, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineCopy(ref b, hasStyleFlags: true));
        register(0x75d2698e, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInlineCopy(ref b, hasStyleFlags: false));

        register(0x68013e72, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInputInlineUrlAuth(ref b, hasStyleFlags: true));
        register(0xd02e7fd4, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInputInlineUrlAuth(ref b, hasStyleFlags: false));

        register(0x7d5e07c7, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInputInlineUserProfile(ref b, hasStyleFlags: true));
        register(0xe988037b, typeof(TKeyboardInlineButton), static (ref ReadOnlyMemory<byte> b) => DeserializeInputInlineUserProfile(ref b, hasStyleFlags: false));

        // Legacy non-bit-compatible entities (L224 -> L237)
        register(0xc27ac8c7, typeof(TBotCommand), DeserializeBotCommandL224);
        register(0xf93cd45c, typeof(TBotVerification), DeserializeBotVerificationL224);
        register(0xb0cd6617, typeof(TBotVerifierSettings), DeserializeBotVerifierSettingsL224);
        register(0x11dfa986, typeof(TUpdateBotChatInviteRequester), DeserializeUpdateBotChatInviteRequesterL224);
    }

    private static IObject DeserializeReplyInlineMarkupLegacy(ref ReadOnlyMemory<byte> buffer)
    {
        var vecCid = buffer.ReadUInt32();
        if (vecCid != VectorConstructorId)
        {
            throw new InvalidDataException($"Expected vector constructor 0x{VectorConstructorId:x8} in legacy replyInlineMarkup, got 0x{vecCid:x8}");
        }

        var rowCount = buffer.ReadInt32();
        TVectorCountGuard.Validate(rowCount, buffer.Length);

        var rows = TVector<IKeyboardInlineButtonRow>.WithCapacity(rowCount);
        for (var r = 0; r < rowCount; r++)
        {
            var rowCid = buffer.ReadUInt32();
            if (rowCid != KeyboardButtonRowConstructorId && rowCid != KeyboardInlineButtonRowConstructorId)
            {
                throw new InvalidDataException($"Expected keyboardButtonRow constructor in legacy replyInlineMarkup, got 0x{rowCid:x8}");
            }

            var btnVecCid = buffer.ReadUInt32();
            if (btnVecCid != VectorConstructorId)
            {
                throw new InvalidDataException($"Expected button vector constructor in legacy replyInlineMarkup, got 0x{btnVecCid:x8}");
            }

            var btnCount = buffer.ReadInt32();
            TVectorCountGuard.Validate(btnCount, buffer.Length);

            var buttons = TVector<IKeyboardInlineButton>.WithCapacity(btnCount);
            for (var b = 0; b < btnCount; b++)
            {
                var btnCid = buffer.ReadUInt32();
                buttons.Add(DeserializeInlineButtonByCid(btnCid, ref buffer));
            }

            rows.Add(new TKeyboardInlineButtonRow { Buttons = buttons });
        }

        return new TReplyInlineMarkup { Rows = rows };
    }

    private static IKeyboardInlineButton DeserializeInlineButtonByCid(uint cid, ref ReadOnlyMemory<byte> buffer)
    {
        return cid switch
        {
            KeyboardInlineButtonL237ConstructorId => DeserializeNativeInlineButton(ref buffer),

            0xd80c25ec => DeserializeInlineUrl(ref buffer, hasStyleFlags: true),
            0x258aff05 => DeserializeInlineUrl(ref buffer, hasStyleFlags: false),

            0xe62bc960 => DeserializeInlineCallback(ref buffer, hasStyleFlags: true),
            0x35bbdb6b => DeserializeInlineCallback(ref buffer, hasStyleFlags: false),

            0x991399fc => DeserializeInlineSwitchInline(ref buffer, hasStyleFlags: true),
            0x93b9fbb5 => DeserializeInlineSwitchInline(ref buffer, hasStyleFlags: false),

            0x89c590f9 => DeserializeInlineSimple(ref buffer, hasStyleFlags: true, new TInlineButtonTypeGame()),
            0x50f41ccf => DeserializeInlineSimple(ref buffer, hasStyleFlags: false, new TInlineButtonTypeGame()),

            0x3fa53905 => DeserializeInlineSimple(ref buffer, hasStyleFlags: true, new TInlineButtonTypeBuy()),
            0xafd93fbb => DeserializeInlineSimple(ref buffer, hasStyleFlags: false, new TInlineButtonTypeBuy()),

            0xf51006f9 => DeserializeInlineUrlAuth(ref buffer, hasStyleFlags: true),
            0x10b78d29 => DeserializeInlineUrlAuth(ref buffer, hasStyleFlags: false),

            0xc0fd5d09 => DeserializeInlineUserProfile(ref buffer, hasStyleFlags: true),
            0x308660c1 => DeserializeInlineUserProfile(ref buffer, hasStyleFlags: false),

            0xe846b1a0 => DeserializeInlineWebView(ref buffer, hasStyleFlags: true),
            0x13767230 => DeserializeInlineWebView(ref buffer, hasStyleFlags: false),

            0xbcc4af10 => DeserializeInlineCopy(ref buffer, hasStyleFlags: true),
            0x75d2698e => DeserializeInlineCopy(ref buffer, hasStyleFlags: false),

            0x68013e72 => DeserializeInputInlineUrlAuth(ref buffer, hasStyleFlags: true),
            0xd02e7fd4 => DeserializeInputInlineUrlAuth(ref buffer, hasStyleFlags: false),

            0x7d5e07c7 => DeserializeInputInlineUserProfile(ref buffer, hasStyleFlags: true),
            0xe988037b => DeserializeInputInlineUserProfile(ref buffer, hasStyleFlags: false),

            // Defensive fallbacks if a reply button was somehow serialized inside a legacy replyInlineMarkup
            0xe15c4370 => DeserializeInlineWebView(ref buffer, hasStyleFlags: true),
            0xa0c0505c => DeserializeInlineWebView(ref buffer, hasStyleFlags: false),
            0x7d170cff => DeserializeInlineSimple(ref buffer, hasStyleFlags: true, new TInlineButtonTypeDisabled()),
            0xa2fa4880 => DeserializeInlineSimple(ref buffer, hasStyleFlags: false, new TInlineButtonTypeDisabled()),

            _ => throw new NotSupportedException($"Unsupported legacy inline keyboard button constructorId:0x{cid:x8}")
        };
    }

    private static TKeyboardInlineButton DeserializeNativeInlineButton(ref ReadOnlyMemory<byte> buffer)
    {
        var btn = new TKeyboardInlineButton();
        btn.Deserialize(ref buffer);
        return btn;
    }

    private static IKeyboardButtonStyle? ReadOptionalStyle(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        if (!hasStyleFlags)
        {
            return null;
        }

        var flags = buffer.ReadInt32();
        return flags.IsBitSet(10) ? buffer.Read<IKeyboardButtonStyle>() : null;
    }

    private static TKeyboardButton BuildReplyButton(IKeyboardButtonStyle? style, string text, IButtonType type)
    {
        var btn = new TKeyboardButton
        {
            Style = style,
            Text = text,
            Type = type
        };
        btn.Flags = btn.CalculateFlags();
        return btn;
    }

    private static TKeyboardInlineButton BuildInlineButton(IKeyboardButtonStyle? style, string text, IInlineButtonType type)
    {
        var btn = new TKeyboardInlineButton
        {
            Style = style,
            Text = text,
            Type = type
        };
        btn.Flags = btn.CalculateFlags();
        return btn;
    }

    // --- Reply button deserializers ---

    private static TKeyboardButton DeserializeButtonDefault(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        return BuildReplyButton(style, text, new TButtonTypeDefault());
    }

    private static TKeyboardButton DeserializeButtonSimpleReply(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags, IButtonType type)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        return BuildReplyButton(style, text, type);
    }

    private static TKeyboardButton DeserializeButtonRequestPoll(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var flags = buffer.ReadInt32();
        IKeyboardButtonStyle? style = hasStyleFlags && flags.IsBitSet(10) ? buffer.Read<IKeyboardButtonStyle>() : null;
        bool? quiz = flags.IsBitSet(0) ? buffer.Read() : null;
        var text = buffer.ReadString();

        var type = new TButtonTypeRequestPoll { Quiz = quiz };
        type.Flags = type.CalculateFlags();
        return BuildReplyButton(style, text, type);
    }

    private static TKeyboardButton DeserializeButtonSimpleWebView(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        var url = buffer.ReadString();
        return BuildReplyButton(style, text, new TButtonTypeSimpleWebView { Url = url });
    }

    private static TKeyboardButton DeserializeButtonRequestPeer(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        var buttonId = buffer.ReadInt32();
        var peerType = buffer.Read<IRequestPeerType>();
        var maxQuantity = buffer.ReadInt32();
        return BuildReplyButton(style, text, new TButtonTypeRequestPeer
        {
            ButtonId = buttonId,
            PeerType = peerType,
            MaxQuantity = maxQuantity
        });
    }

    private static TKeyboardButton DeserializeInputButtonRequestPeer(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var flags = buffer.ReadInt32();
        var nameRequested = flags.IsBitSet(0);
        var usernameRequested = flags.IsBitSet(1);
        var photoRequested = flags.IsBitSet(2);
        IKeyboardButtonStyle? style = hasStyleFlags && flags.IsBitSet(10) ? buffer.Read<IKeyboardButtonStyle>() : null;
        var text = buffer.ReadString();
        var buttonId = buffer.ReadInt32();
        var peerType = buffer.Read<IRequestPeerType>();
        var maxQuantity = buffer.ReadInt32();

        var type = new TInputButtonTypeRequestPeer
        {
            NameRequested = nameRequested,
            UsernameRequested = usernameRequested,
            PhotoRequested = photoRequested,
            ButtonId = buttonId,
            PeerType = peerType,
            MaxQuantity = maxQuantity
        };
        type.Flags = type.CalculateFlags();
        return BuildReplyButton(style, text, type);
    }

    // --- Inline button deserializers ---

    private static TKeyboardInlineButton DeserializeInlineUrl(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        var url = buffer.ReadString();
        return BuildInlineButton(style, text, new TInlineButtonTypeUrl { Url = url });
    }

    private static TKeyboardInlineButton DeserializeInlineCallback(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var flags = buffer.ReadInt32();
        var requiresPassword = flags.IsBitSet(0);
        IKeyboardButtonStyle? style = hasStyleFlags && flags.IsBitSet(10) ? buffer.Read<IKeyboardButtonStyle>() : null;
        var text = buffer.ReadString();
        var data = buffer.ReadBytes();

        var type = new TInlineButtonTypeCallback
        {
            RequiresPassword = requiresPassword,
            Data = data
        };
        type.Flags = type.CalculateFlags();
        return BuildInlineButton(style, text, type);
    }

    private static TKeyboardInlineButton DeserializeInlineSwitchInline(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var flags = buffer.ReadInt32();
        var samePeer = flags.IsBitSet(0);
        IKeyboardButtonStyle? style = hasStyleFlags && flags.IsBitSet(10) ? buffer.Read<IKeyboardButtonStyle>() : null;
        var text = buffer.ReadString();
        var query = buffer.ReadString();
        TVector<IInlineQueryPeerType>? peerTypes = flags.IsBitSet(1) ? buffer.Read<TVector<IInlineQueryPeerType>>() : null;

        var type = new TInlineButtonTypeSwitchInline
        {
            SamePeer = samePeer,
            Query = query,
            PeerTypes = peerTypes
        };
        type.Flags = type.CalculateFlags();
        return BuildInlineButton(style, text, type);
    }

    private static TKeyboardInlineButton DeserializeInlineSimple(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags, IInlineButtonType type)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        return BuildInlineButton(style, text, type);
    }

    private static TKeyboardInlineButton DeserializeInlineUrlAuth(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var flags = buffer.ReadInt32();
        IKeyboardButtonStyle? style = hasStyleFlags && flags.IsBitSet(10) ? buffer.Read<IKeyboardButtonStyle>() : null;
        var text = buffer.ReadString();
        string? fwdText = flags.IsBitSet(0) ? buffer.ReadString() : null;
        var url = buffer.ReadString();
        var buttonId = buffer.ReadInt32();

        var type = new TInlineButtonTypeUrlAuth
        {
            FwdText = fwdText,
            Url = url,
            ButtonId = buttonId
        };
        type.Flags = type.CalculateFlags();
        return BuildInlineButton(style, text, type);
    }

    private static TKeyboardInlineButton DeserializeInlineUserProfile(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        var userId = buffer.ReadInt64();
        return BuildInlineButton(style, text, new TInlineButtonTypeUserProfile { UserId = userId });
    }

    private static TKeyboardInlineButton DeserializeInlineWebView(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        var url = buffer.ReadString();
        return BuildInlineButton(style, text, new TInlineButtonTypeWebView { Url = url });
    }

    private static TKeyboardInlineButton DeserializeInlineCopy(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        var copyText = buffer.ReadString();
        return BuildInlineButton(style, text, new TInlineButtonTypeCopy { CopyText = copyText });
    }

    private static TKeyboardInlineButton DeserializeInputInlineUrlAuth(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var flags = buffer.ReadInt32();
        var requestWriteAccess = flags.IsBitSet(0);
        IKeyboardButtonStyle? style = hasStyleFlags && flags.IsBitSet(10) ? buffer.Read<IKeyboardButtonStyle>() : null;
        var text = buffer.ReadString();
        string? fwdText = flags.IsBitSet(1) ? buffer.ReadString() : null;
        var url = buffer.ReadString();
        var bot = buffer.Read<IInputUser>();

        var type = new TInputInlineButtonTypeUrlAuth
        {
            RequestWriteAccess = requestWriteAccess,
            FwdText = fwdText,
            Url = url,
            Bot = bot
        };
        type.Flags = type.CalculateFlags();
        return BuildInlineButton(style, text, type);
    }

    private static TKeyboardInlineButton DeserializeInputInlineUserProfile(ref ReadOnlyMemory<byte> buffer, bool hasStyleFlags)
    {
        var style = ReadOptionalStyle(ref buffer, hasStyleFlags);
        var text = buffer.ReadString();
        var userId = buffer.Read<IInputUser>();
        return BuildInlineButton(style, text, new TInputInlineButtonTypeUserProfile { UserId = userId });
    }

    // --- Other non-bit-compatible L224 entities ---

    private static IObject DeserializeBotCommandL224(ref ReadOnlyMemory<byte> buffer)
    {
        var command = buffer.ReadString();
        var description = buffer.ReadString();
        return new TBotCommand
        {
            Command = command,
            Description = description
        };
    }

    private static IObject DeserializeBotVerificationL224(ref ReadOnlyMemory<byte> buffer)
    {
        var botId = buffer.ReadInt64();
        var icon = buffer.ReadInt64();
        var description = buffer.ReadString();
        return new TBotVerification
        {
            BotId = botId,
            Icon = icon,
            Description = new TTextWithEntities
            {
                Text = description,
                Entities = []
            }
        };
    }

    private static IObject DeserializeBotVerifierSettingsL224(ref ReadOnlyMemory<byte> buffer)
    {
        var flags = buffer.ReadInt32();
        var canModifyCustomDescription = flags.IsBitSet(1);
        var icon = buffer.ReadInt64();
        var company = buffer.ReadString();
        string? customDescription = flags.IsBitSet(0) ? buffer.ReadString() : null;

        var result = new TBotVerifierSettings
        {
            CanModifyCustomDescription = canModifyCustomDescription,
            Icon = icon,
            Company = company,
            CustomDescription = customDescription == null
                ? null
                : new TTextWithEntities { Text = customDescription, Entities = [] }
        };
        result.Flags = result.CalculateFlags();
        return result;
    }

    private static IObject DeserializeUpdateBotChatInviteRequesterL224(ref ReadOnlyMemory<byte> buffer)
    {
        var peer = buffer.Read<IPeer>();
        var date = buffer.ReadInt32();
        var userId = buffer.ReadInt64();
        var about = buffer.ReadString();
        var invite = buffer.Read<IExportedChatInvite>();
        var qts = buffer.ReadInt32();
        return new TUpdateBotChatInviteRequester
        {
            Peer = peer,
            Date = date,
            UserId = userId,
            About = about,
            Invite = invite,
            Qts = qts
        };
    }
}
