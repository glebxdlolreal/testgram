using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace MyTelegram.Schema.Extensions;

public static class LegacyReplyMarkupJsonExtensions
{
    /// <summary>
    /// Registers <see cref="LegacyReplyMarkupJsonConverter"/> and clears generated
    /// <c>[JsonDerivedType]</c> polymorphism metadata on <see cref="IReplyMarkup"/> across every
    /// resolver in <see cref="JsonSerializerOptions.TypeInfoResolverChain"/> (including NativeAOT
    /// source-generated <see cref="JsonSerializerContext"/>s) so System.Text.Json delegates
    /// <c>$type</c> handling to the legacy-compatible converter without throwing
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    public static JsonSerializerOptions AddLegacyReplyMarkupCompat(this JsonSerializerOptions options)
    {
        if (!options.Converters.Any(c => c is LegacyReplyMarkupJsonConverter))
        {
            options.Converters.Add(new LegacyReplyMarkupJsonConverter());
        }

        if (options.TypeInfoResolverChain.Count == 0)
        {
            options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        }

        for (var i = 0; i < options.TypeInfoResolverChain.Count; i++)
        {
            options.TypeInfoResolverChain[i] = options.TypeInfoResolverChain[i].WithAddedModifier(ClearReplyMarkupPolymorphism);
        }

        return options;
    }

    private static void ClearReplyMarkupPolymorphism(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Type == typeof(IReplyMarkup))
        {
            typeInfo.PolymorphismOptions = null;
        }
    }
}

/// <summary>
/// <see cref="System.Text.Json"/> converter for <see cref="IReplyMarkup"/> that seamlessly upgrades
/// persisted Layer &lt;= 234 EventFlow JSON events (<c>TReplyInlineMarkup</c> containing
/// <c>TKeyboardButtonRow</c> + deleted <c>TKeyboardButtonCallback</c>/<c>TKeyboardButtonUrl</c>/etc.,
/// and <c>TReplyKeyboardMarkup</c> containing <c>TKeyboardButton</c> without <c>Type</c>) into
/// native Layer 237 instances while always serializing in native Layer 237 JSON format.
/// </summary>
public sealed class LegacyReplyMarkupJsonConverter : JsonConverter<IReplyMarkup>
{
    public override IReplyMarkup? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        using var doc = JsonDocument.ParseValue(ref reader);
        return DeserializeMarkup(doc.RootElement, options);
    }

    public override void Write(Utf8JsonWriter writer, IReplyMarkup value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case TReplyInlineMarkup inlineMarkup:
                writer.WriteStartObject();
                writer.WriteString("$type", nameof(TReplyInlineMarkup));
                if (inlineMarkup.ForceReply)
                {
                    writer.WriteBoolean("ForceReply", true);
                }
                writer.WritePropertyName("Rows");
                writer.WriteStartArray();
                if (inlineMarkup.Rows != null)
                {
                    foreach (var row in inlineMarkup.Rows)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("$type", nameof(TKeyboardInlineButtonRow));
                        writer.WritePropertyName("Buttons");
                        writer.WriteStartArray();
                        if (row.Buttons != null)
                        {
                            foreach (var btn in row.Buttons)
                            {
                                WriteInlineButton(writer, btn, options);
                            }
                        }
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                break;

            case TReplyKeyboardMarkup kbMarkup:
                writer.WriteStartObject();
                writer.WriteString("$type", nameof(TReplyKeyboardMarkup));
                if (kbMarkup.Resize) writer.WriteBoolean("Resize", true);
                if (kbMarkup.SingleUse) writer.WriteBoolean("SingleUse", true);
                if (kbMarkup.Selective) writer.WriteBoolean("Selective", true);
                if (kbMarkup.Persistent) writer.WriteBoolean("Persistent", true);
                if (kbMarkup.ForceReply) writer.WriteBoolean("ForceReply", true);
                if (kbMarkup.Placeholder != null) writer.WriteString("Placeholder", kbMarkup.Placeholder);
                writer.WritePropertyName("Rows");
                writer.WriteStartArray();
                if (kbMarkup.Rows != null)
                {
                    foreach (var row in kbMarkup.Rows)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("$type", nameof(TKeyboardButtonRow));
                        writer.WritePropertyName("Buttons");
                        writer.WriteStartArray();
                        if (row.Buttons != null)
                        {
                            foreach (var btn in row.Buttons)
                            {
                                WriteReplyButton(writer, btn, options);
                            }
                        }
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                break;

            case TReplyKeyboardHide hide:
                writer.WriteStartObject();
                writer.WriteString("$type", nameof(TReplyKeyboardHide));
                if (hide.Selective) writer.WriteBoolean("Selective", true);
                writer.WriteEndObject();
                break;

            case TReplyKeyboardForceReply forceReply:
                writer.WriteStartObject();
                writer.WriteString("$type", nameof(TReplyKeyboardForceReply));
                if (forceReply.SingleUse) writer.WriteBoolean("SingleUse", true);
                if (forceReply.Selective) writer.WriteBoolean("Selective", true);
                if (forceReply.Placeholder != null) writer.WriteString("Placeholder", forceReply.Placeholder);
                writer.WriteEndObject();
                break;

            default:
                throw new JsonException($"Unsupported IReplyMarkup implementation '{value.GetType().Name}'.");
        }
    }

    private static IReplyMarkup DeserializeMarkup(JsonElement el, JsonSerializerOptions options)
    {
        var disc = GetString(el, "$type");
        return disc switch
        {
            nameof(TReplyInlineMarkup) => DeserializeInlineMarkup(el, options),
            nameof(TReplyKeyboardMarkup) => DeserializeKeyboardMarkup(el, options),
            nameof(TReplyKeyboardHide) => new TReplyKeyboardHide
            {
                Selective = GetBool(el, "Selective")
            },
            nameof(TReplyKeyboardForceReply) => new TReplyKeyboardForceReply
            {
                SingleUse = GetBool(el, "SingleUse"),
                Selective = GetBool(el, "Selective"),
                Placeholder = GetString(el, "Placeholder")
            },
            _ => throw new JsonException($"Unknown IReplyMarkup JSON $type '{disc ?? "<null>"}'.")
        };
    }

    private static TReplyInlineMarkup DeserializeInlineMarkup(JsonElement el, JsonSerializerOptions options)
    {
        var rows = new TVector<IKeyboardInlineButtonRow>();
        if (el.TryGetProperty("Rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var rowEl in rowsEl.EnumerateArray())
            {
                if (rowEl.ValueKind != JsonValueKind.Object) continue;
                var buttons = new TVector<IKeyboardInlineButton>();
                if (rowEl.TryGetProperty("Buttons", out var btnsEl) && btnsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var btnEl in btnsEl.EnumerateArray())
                    {
                        if (btnEl.ValueKind != JsonValueKind.Object) continue;
                        buttons.Add(DeserializeInlineButton(btnEl, options));
                    }
                }
                rows.Add(new TKeyboardInlineButtonRow { Buttons = buttons });
            }
        }

        return new TReplyInlineMarkup
        {
            ForceReply = GetBool(el, "ForceReply"),
            Rows = rows
        };
    }

    private static TReplyKeyboardMarkup DeserializeKeyboardMarkup(JsonElement el, JsonSerializerOptions options)
    {
        var rows = new TVector<IKeyboardButtonRow>();
        if (el.TryGetProperty("Rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var rowEl in rowsEl.EnumerateArray())
            {
                if (rowEl.ValueKind != JsonValueKind.Object) continue;
                var buttons = new TVector<IKeyboardButton>();
                if (rowEl.TryGetProperty("Buttons", out var btnsEl) && btnsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var btnEl in btnsEl.EnumerateArray())
                    {
                        if (btnEl.ValueKind != JsonValueKind.Object) continue;
                        buttons.Add(DeserializeReplyButton(btnEl, options));
                    }
                }
                rows.Add(new TKeyboardButtonRow { Buttons = buttons });
            }
        }

        return new TReplyKeyboardMarkup
        {
            Resize = GetBool(el, "Resize"),
            SingleUse = GetBool(el, "SingleUse"),
            Selective = GetBool(el, "Selective"),
            Persistent = GetBool(el, "Persistent"),
            ForceReply = GetBool(el, "ForceReply"),
            Placeholder = GetString(el, "Placeholder"),
            Rows = rows
        };
    }

    private static IKeyboardInlineButton DeserializeInlineButton(JsonElement el, JsonSerializerOptions options)
    {
        var disc = GetString(el, "$type");
        var style = DeserializeStyle(el);
        var text = GetString(el, "Text") ?? string.Empty;

        if (disc == nameof(TKeyboardInlineButton) && el.TryGetProperty("Type", out var typeEl) && typeEl.ValueKind == JsonValueKind.Object)
        {
            return new TKeyboardInlineButton
            {
                Style = style,
                Text = text,
                Type = DeserializeInlineButtonType(typeEl, options)
            };
        }

        IInlineButtonType inlineType = disc switch
        {
            "TKeyboardButtonCallback" => new TInlineButtonTypeCallback
            {
                RequiresPassword = GetBool(el, "RequiresPassword"),
                Data = GetLegacyCallbackBytes(el, "Data")
            },
            "TKeyboardButtonUrl" => new TInlineButtonTypeUrl
            {
                Url = GetString(el, "Url") ?? string.Empty
            },
            "TKeyboardButtonBuy" => new TInlineButtonTypeBuy(),
            "TKeyboardButtonGame" => new TInlineButtonTypeGame(),
            "TKeyboardButtonWebView" => new TInlineButtonTypeWebView
            {
                Url = GetString(el, "Url") ?? string.Empty
            },
            "TKeyboardButtonCopy" => new TInlineButtonTypeCopy
            {
                CopyText = GetString(el, "CopyText") ?? string.Empty
            },
            "TKeyboardButtonSwitchInline" => new TInlineButtonTypeSwitchInline
            {
                SamePeer = GetBool(el, "SamePeer"),
                Query = GetString(el, "Query") ?? string.Empty,
                PeerTypes = DeserializeSub<TVector<IInlineQueryPeerType>>(el, "PeerTypes", options)
            },
            "TKeyboardButtonUrlAuth" => new TInlineButtonTypeUrlAuth
            {
                FwdText = GetString(el, "FwdText"),
                Url = GetString(el, "Url") ?? string.Empty,
                ButtonId = GetInt(el, "ButtonId")
            },
            "TInputKeyboardButtonUrlAuth" => new TInputInlineButtonTypeUrlAuth
            {
                RequestWriteAccess = GetBool(el, "RequestWriteAccess"),
                FwdText = GetString(el, "FwdText"),
                Url = GetString(el, "Url") ?? string.Empty,
                Bot = DeserializeSub<IInputUser>(el, "Bot", options)
            },
            "TKeyboardButtonUserProfile" => new TInlineButtonTypeUserProfile
            {
                UserId = GetLong(el, "UserId")
            },
            "TInputKeyboardButtonUserProfile" => new TInputInlineButtonTypeUserProfile
            {
                UserId = DeserializeSub<IInputUser>(el, "UserId", options) ?? new TInputUserEmpty()
            },
            _ => new TInlineButtonTypeCallback { Data = ReadOnlyMemory<byte>.Empty }
        };

        return new TKeyboardInlineButton { Style = style, Text = text, Type = inlineType };
    }

    private static IInlineButtonType DeserializeInlineButtonType(JsonElement el, JsonSerializerOptions options)
    {
        var disc = GetString(el, "$type");
        return disc switch
        {
            nameof(TInlineButtonTypeCallback) => new TInlineButtonTypeCallback
            {
                RequiresPassword = GetBool(el, "RequiresPassword"),
                Data = GetBase64Bytes(el, "Data")
            },
            nameof(TInlineButtonTypeUrl) => new TInlineButtonTypeUrl { Url = GetString(el, "Url") ?? string.Empty },
            nameof(TInlineButtonTypeBuy) => new TInlineButtonTypeBuy(),
            nameof(TInlineButtonTypeGame) => new TInlineButtonTypeGame(),
            nameof(TInlineButtonTypeDisabled) => new TInlineButtonTypeDisabled(),
            nameof(TInlineButtonTypeWebView) => new TInlineButtonTypeWebView { Url = GetString(el, "Url") ?? string.Empty },
            nameof(TInlineButtonTypeCopy) => new TInlineButtonTypeCopy { CopyText = GetString(el, "CopyText") ?? string.Empty },
            nameof(TInlineButtonTypeSwitchInline) => new TInlineButtonTypeSwitchInline
            {
                SamePeer = GetBool(el, "SamePeer"),
                Query = GetString(el, "Query") ?? string.Empty,
                PeerTypes = DeserializeSub<TVector<IInlineQueryPeerType>>(el, "PeerTypes", options)
            },
            nameof(TInlineButtonTypeUrlAuth) => new TInlineButtonTypeUrlAuth
            {
                FwdText = GetString(el, "FwdText"),
                Url = GetString(el, "Url") ?? string.Empty,
                ButtonId = GetInt(el, "ButtonId")
            },
            nameof(TInputInlineButtonTypeUrlAuth) => new TInputInlineButtonTypeUrlAuth
            {
                RequestWriteAccess = GetBool(el, "RequestWriteAccess"),
                FwdText = GetString(el, "FwdText"),
                Url = GetString(el, "Url") ?? string.Empty,
                Bot = DeserializeSub<IInputUser>(el, "Bot", options)
            },
            nameof(TInlineButtonTypeUserProfile) => new TInlineButtonTypeUserProfile { UserId = GetLong(el, "UserId") },
            nameof(TInputInlineButtonTypeUserProfile) => new TInputInlineButtonTypeUserProfile
            {
                UserId = DeserializeSub<IInputUser>(el, "UserId", options) ?? new TInputUserEmpty()
            },
            _ => new TInlineButtonTypeCallback { Data = ReadOnlyMemory<byte>.Empty }
        };
    }

    private static IKeyboardButton DeserializeReplyButton(JsonElement el, JsonSerializerOptions options)
    {
        var disc = GetString(el, "$type");
        var style = DeserializeStyle(el);
        var text = GetString(el, "Text") ?? string.Empty;

        if (disc == nameof(TKeyboardButton) && el.TryGetProperty("Type", out var typeEl) && typeEl.ValueKind == JsonValueKind.Object)
        {
            return new TKeyboardButton
            {
                Style = style,
                Text = text,
                Type = DeserializeButtonType(typeEl, options)
            };
        }

        IButtonType buttonType = disc switch
        {
            nameof(TKeyboardButton) => new TButtonTypeDefault(),
            "TKeyboardButtonRequestPhone" => new TButtonTypeRequestPhone(),
            "TKeyboardButtonRequestGeoLocation" => new TButtonTypeRequestGeoLocation(),
            "TKeyboardButtonRequestPoll" => new TButtonTypeRequestPoll { Quiz = GetNullableBool(el, "Quiz") },
            "TKeyboardButtonRequestPeer" => new TButtonTypeRequestPeer
            {
                ButtonId = GetInt(el, "ButtonId"),
                PeerType = DeserializeSub<IRequestPeerType>(el, "PeerType", options) ?? new TRequestPeerTypeUser(),
                MaxQuantity = GetInt(el, "MaxQuantity")
            },
            "TInputKeyboardButtonRequestPeer" => new TInputButtonTypeRequestPeer
            {
                NameRequested = GetBool(el, "NameRequested"),
                UsernameRequested = GetBool(el, "UsernameRequested"),
                PhotoRequested = GetBool(el, "PhotoRequested"),
                ButtonId = GetInt(el, "ButtonId"),
                PeerType = DeserializeSub<IRequestPeerType>(el, "PeerType", options) ?? new TRequestPeerTypeUser(),
                MaxQuantity = GetInt(el, "MaxQuantity")
            },
            "TKeyboardButtonSimpleWebView" => new TButtonTypeSimpleWebView { Url = GetString(el, "Url") ?? string.Empty },
            _ => new TButtonTypeDefault()
        };

        return new TKeyboardButton { Style = style, Text = text, Type = buttonType };
    }

    private static IButtonType DeserializeButtonType(JsonElement el, JsonSerializerOptions options)
    {
        var disc = GetString(el, "$type");
        return disc switch
        {
            nameof(TButtonTypeDefault) => new TButtonTypeDefault(),
            nameof(TButtonTypeRequestPhone) => new TButtonTypeRequestPhone(),
            nameof(TButtonTypeRequestGeoLocation) => new TButtonTypeRequestGeoLocation(),
            nameof(TButtonTypeRequestPoll) => new TButtonTypeRequestPoll { Quiz = GetNullableBool(el, "Quiz") },
            nameof(TButtonTypeRequestPeer) => new TButtonTypeRequestPeer
            {
                ButtonId = GetInt(el, "ButtonId"),
                PeerType = DeserializeSub<IRequestPeerType>(el, "PeerType", options) ?? new TRequestPeerTypeUser(),
                MaxQuantity = GetInt(el, "MaxQuantity")
            },
            nameof(TInputButtonTypeRequestPeer) => new TInputButtonTypeRequestPeer
            {
                NameRequested = GetBool(el, "NameRequested"),
                UsernameRequested = GetBool(el, "UsernameRequested"),
                PhotoRequested = GetBool(el, "PhotoRequested"),
                ButtonId = GetInt(el, "ButtonId"),
                PeerType = DeserializeSub<IRequestPeerType>(el, "PeerType", options) ?? new TRequestPeerTypeUser(),
                MaxQuantity = GetInt(el, "MaxQuantity")
            },
            nameof(TButtonTypeSimpleWebView) => new TButtonTypeSimpleWebView { Url = GetString(el, "Url") ?? string.Empty },
            _ => new TButtonTypeDefault()
        };
    }

    private static void WriteInlineButton(Utf8JsonWriter writer, IKeyboardInlineButton btn, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("$type", nameof(TKeyboardInlineButton));
        WriteStyle(writer, btn.Style);
        writer.WriteString("Text", btn.Text ?? string.Empty);
        writer.WritePropertyName("Type");
        WriteInlineButtonType(writer, (btn as TKeyboardInlineButton)?.Type, options);
        writer.WriteEndObject();
    }

    private static void WriteInlineButtonType(Utf8JsonWriter writer, IInlineButtonType? type, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        switch (type)
        {
            case TInlineButtonTypeCallback cb:
                writer.WriteString("$type", nameof(TInlineButtonTypeCallback));
                if (cb.RequiresPassword) writer.WriteBoolean("RequiresPassword", true);
                writer.WriteBase64String("Data", cb.Data.Span);
                break;
            case TInlineButtonTypeUrl url:
                writer.WriteString("$type", nameof(TInlineButtonTypeUrl));
                writer.WriteString("Url", url.Url ?? string.Empty);
                break;
            case TInlineButtonTypeBuy:
                writer.WriteString("$type", nameof(TInlineButtonTypeBuy));
                break;
            case TInlineButtonTypeGame:
                writer.WriteString("$type", nameof(TInlineButtonTypeGame));
                break;
            case TInlineButtonTypeDisabled:
                writer.WriteString("$type", nameof(TInlineButtonTypeDisabled));
                break;
            case TInlineButtonTypeWebView wv:
                writer.WriteString("$type", nameof(TInlineButtonTypeWebView));
                writer.WriteString("Url", wv.Url ?? string.Empty);
                break;
            case TInlineButtonTypeCopy cp:
                writer.WriteString("$type", nameof(TInlineButtonTypeCopy));
                writer.WriteString("CopyText", cp.CopyText ?? string.Empty);
                break;
            case TInlineButtonTypeSwitchInline sw:
                writer.WriteString("$type", nameof(TInlineButtonTypeSwitchInline));
                if (sw.SamePeer) writer.WriteBoolean("SamePeer", true);
                writer.WriteString("Query", sw.Query ?? string.Empty);
                if (sw.PeerTypes != null)
                {
                    writer.WritePropertyName("PeerTypes");
                    JsonSerializer.Serialize(writer, sw.PeerTypes, options);
                }
                break;
            case TInlineButtonTypeUrlAuth ua:
                writer.WriteString("$type", nameof(TInlineButtonTypeUrlAuth));
                if (ua.FwdText != null) writer.WriteString("FwdText", ua.FwdText);
                writer.WriteString("Url", ua.Url ?? string.Empty);
                writer.WriteNumber("ButtonId", ua.ButtonId);
                break;
            case TInputInlineButtonTypeUrlAuth iua:
                writer.WriteString("$type", nameof(TInputInlineButtonTypeUrlAuth));
                if (iua.RequestWriteAccess) writer.WriteBoolean("RequestWriteAccess", true);
                if (iua.FwdText != null) writer.WriteString("FwdText", iua.FwdText);
                writer.WriteString("Url", iua.Url ?? string.Empty);
                if (iua.Bot != null)
                {
                    writer.WritePropertyName("Bot");
                    JsonSerializer.Serialize(writer, iua.Bot, options);
                }
                break;
            case TInlineButtonTypeUserProfile up:
                writer.WriteString("$type", nameof(TInlineButtonTypeUserProfile));
                writer.WriteNumber("UserId", up.UserId);
                break;
            case TInputInlineButtonTypeUserProfile iup:
                writer.WriteString("$type", nameof(TInputInlineButtonTypeUserProfile));
                writer.WritePropertyName("UserId");
                JsonSerializer.Serialize(writer, iup.UserId, options);
                break;
            default:
                writer.WriteString("$type", nameof(TInlineButtonTypeCallback));
                writer.WriteBase64String("Data", ReadOnlySpan<byte>.Empty);
                break;
        }
        writer.WriteEndObject();
    }

    private static void WriteReplyButton(Utf8JsonWriter writer, IKeyboardButton btn, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("$type", nameof(TKeyboardButton));
        WriteStyle(writer, btn.Style);
        writer.WriteString("Text", btn.Text ?? string.Empty);
        writer.WritePropertyName("Type");
        WriteButtonType(writer, (btn as TKeyboardButton)?.Type, options);
        writer.WriteEndObject();
    }

    private static void WriteButtonType(Utf8JsonWriter writer, IButtonType? type, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        switch (type)
        {
            case TButtonTypeRequestPhone:
                writer.WriteString("$type", nameof(TButtonTypeRequestPhone));
                break;
            case TButtonTypeRequestGeoLocation:
                writer.WriteString("$type", nameof(TButtonTypeRequestGeoLocation));
                break;
            case TButtonTypeRequestPoll poll:
                writer.WriteString("$type", nameof(TButtonTypeRequestPoll));
                if (poll.Quiz.HasValue) writer.WriteBoolean("Quiz", poll.Quiz.Value);
                break;
            case TButtonTypeRequestPeer peer:
                writer.WriteString("$type", nameof(TButtonTypeRequestPeer));
                writer.WriteNumber("ButtonId", peer.ButtonId);
                writer.WritePropertyName("PeerType");
                JsonSerializer.Serialize(writer, peer.PeerType, options);
                writer.WriteNumber("MaxQuantity", peer.MaxQuantity);
                break;
            case TInputButtonTypeRequestPeer ipeer:
                writer.WriteString("$type", nameof(TInputButtonTypeRequestPeer));
                if (ipeer.NameRequested) writer.WriteBoolean("NameRequested", true);
                if (ipeer.UsernameRequested) writer.WriteBoolean("UsernameRequested", true);
                if (ipeer.PhotoRequested) writer.WriteBoolean("PhotoRequested", true);
                writer.WriteNumber("ButtonId", ipeer.ButtonId);
                writer.WritePropertyName("PeerType");
                JsonSerializer.Serialize(writer, ipeer.PeerType, options);
                writer.WriteNumber("MaxQuantity", ipeer.MaxQuantity);
                break;
            case TButtonTypeSimpleWebView swv:
                writer.WriteString("$type", nameof(TButtonTypeSimpleWebView));
                writer.WriteString("Url", swv.Url ?? string.Empty);
                break;
            default:
                writer.WriteString("$type", nameof(TButtonTypeDefault));
                break;
        }
        writer.WriteEndObject();
    }

    private static IKeyboardButtonStyle? DeserializeStyle(JsonElement el)
    {
        if (!el.TryGetProperty("Style", out var styleEl) || styleEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new TKeyboardButtonStyle
        {
            BgPrimary = GetBool(styleEl, "BgPrimary"),
            BgDanger = GetBool(styleEl, "BgDanger"),
            BgSuccess = GetBool(styleEl, "BgSuccess"),
            Icon = GetNullableLong(styleEl, "Icon")
        };
    }

    private static void WriteStyle(Utf8JsonWriter writer, IKeyboardButtonStyle? style)
    {
        if (style is not TKeyboardButtonStyle s) return;
        writer.WritePropertyName("Style");
        writer.WriteStartObject();
        writer.WriteString("$type", nameof(TKeyboardButtonStyle));
        if (s.BgPrimary) writer.WriteBoolean("BgPrimary", true);
        if (s.BgDanger) writer.WriteBoolean("BgDanger", true);
        if (s.BgSuccess) writer.WriteBoolean("BgSuccess", true);
        if (s.Icon.HasValue) writer.WriteNumber("Icon", s.Icon.Value);
        writer.WriteEndObject();
    }

    private static T? DeserializeSub<T>(JsonElement el, string prop, JsonSerializerOptions options) where T : class
    {
        if (!el.TryGetProperty(prop, out var subEl) || subEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return subEl.Deserialize<T>(options);
    }

    private static ReadOnlyMemory<byte> GetLegacyCallbackBytes(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        if (v.ValueKind == JsonValueKind.String)
        {
            // Layer <= 224 TKeyboardButtonCallback.Data was a plain UTF-8 string in EventFlow JSON.
            return Encoding.UTF8.GetBytes(v.GetString() ?? string.Empty);
        }

        if (v.ValueKind == JsonValueKind.Array)
        {
            var list = new List<byte>();
            foreach (var b in v.EnumerateArray()) list.Add(b.GetByte());
            return list.ToArray();
        }

        return ReadOnlyMemory<byte>.Empty;
    }

    private static ReadOnlyMemory<byte> GetBase64Bytes(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (string.IsNullOrEmpty(s)) return ReadOnlyMemory<byte>.Empty;
            try
            {
                return Convert.FromBase64String(s);
            }
            catch (FormatException)
            {
                return Encoding.UTF8.GetBytes(s);
            }
        }

        return ReadOnlyMemory<byte>.Empty;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool GetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool? GetNullableBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v)
            ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    private static int GetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static long GetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0L;

    private static long? GetNullableLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;
}
