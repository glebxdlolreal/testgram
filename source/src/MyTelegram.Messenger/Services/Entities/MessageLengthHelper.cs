namespace MyTelegram.Messenger.Services.Entities;

/// <summary>
/// Text length limits, counted in UTF-16 code units so that they agree with the units entity
/// offsets use. Without these checks a client can store a text no other client can address with an
/// <c>int</c> entity offset.
/// <para>
/// The values mirror the app config served by <c>AppConfigHelper.g.cs</c> (keys
/// <c>caption_length_limit_default</c> / <c>caption_length_limit_premium</c>); that file is
/// generated, so the constants are mirrored here rather than parsed back out of the generated JSON,
/// the same way <see cref="MyTelegram.Messenger.Helpers.TodoListHelper"/> does it.
/// </para>
/// </summary>
internal static class MessageLengthHelper
{
    /// <summary>Maximum length of a plain text message for non-Premium users (<c>message_length_limit_default</c>).</summary>
    public const int MessageLengthMax = 4096;

    /// <summary>Maximum length of a plain text message for Premium users (<c>message_length_limit_premium</c>).</summary>
    public const int MessageLengthLimitPremium = 8192;

    /// <inheritdoc cref="MessageLengthMax"/>
    public const int CaptionLengthLimitDefault = 1024;

    /// <inheritdoc cref="MessageLengthMax"/>
    public const int CaptionLengthLimitPremium = 4096;

    /// <summary>Maximum length of a reply quote (<c>quote_length_max</c>).</summary>
    public const int QuoteLengthMax = 1024;

    public static int GetMessageLimit(bool isPremium, IAppConfigHelper? appConfigHelper = null)
    {
        if (appConfigHelper == null)
        {
            return isPremium ? MessageLengthLimitPremium : MessageLengthMax;
        }

        return isPremium
            ? Math.Max(1, appConfigHelper.GetInt32Value("message_length_limit_premium", MessageLengthLimitPremium))
            : Math.Max(1, appConfigHelper.GetInt32Value("message_length_limit_default", MessageLengthMax));
    }

    public static int GetFastPathMessageLimit(IAppConfigHelper? appConfigHelper = null) =>
        Math.Min(GetMessageLimit(isPremium: false, appConfigHelper), GetMessageLimit(isPremium: true, appConfigHelper));

    public static int GetCaptionLimit(bool isPremium, IAppConfigHelper? appConfigHelper = null)
    {
        if (appConfigHelper == null)
        {
            return isPremium ? CaptionLengthLimitPremium : CaptionLengthLimitDefault;
        }

        return isPremium
            ? Math.Max(1, appConfigHelper.GetInt32Value("caption_length_limit_premium", CaptionLengthLimitPremium))
            : Math.Max(1, appConfigHelper.GetInt32Value("caption_length_limit_default", CaptionLengthLimitDefault));
    }

    public static int GetFastPathCaptionLimit(IAppConfigHelper? appConfigHelper = null) =>
        Math.Min(GetCaptionLimit(isPremium: false, appConfigHelper), GetCaptionLimit(isPremium: true, appConfigHelper));

    public static int GetQuoteLimit(IAppConfigHelper? appConfigHelper = null)
    {
        return appConfigHelper == null
            ? QuoteLengthMax
            : Math.Max(1, appConfigHelper.GetInt32Value("quote_length_max", QuoteLengthMax));
    }

    /// <summary>Throws <c>MESSAGE_TOO_LONG</c> when a plain text message is over the default limit.</summary>
    public static void ValidateMessage(string? message, IAppConfigHelper? appConfigHelper = null)
    {
        Validate(message, GetMessageLimit(isPremium: false, appConfigHelper));
    }

    /// <summary>Throws <c>MESSAGE_TOO_LONG</c> when a plain text message is over the caller's limit.</summary>
    public static void ValidateMessage(string? message, bool isPremium, IAppConfigHelper? appConfigHelper = null)
    {
        Validate(message, GetMessageLimit(isPremium, appConfigHelper));
    }

    /// <summary>Throws <c>MEDIA_CAPTION_TOO_LONG</c> when a media caption is over the limit.</summary>
    public static void ValidateCaption(string? caption, bool isPremium, IAppConfigHelper? appConfigHelper = null)
    {
        var limit = GetCaptionLimit(isPremium, appConfigHelper);
        if (caption != null && caption.Length > limit)
        {
            RpcErrors.RpcErrors400.MediaCaptionTooLong.ThrowRpcError();
        }
    }

    /// <summary>Throws <c>QUOTE_TEXT_INVALID</c> when a reply quote exceeds <c>quote_length_max</c>.</summary>
    public static void ValidateQuote(IInputReplyTo? replyTo, IAppConfigHelper? appConfigHelper = null)
    {
        if (replyTo is not TInputReplyToMessage message)
        {
            return;
        }

        var limit = GetQuoteLimit(appConfigHelper);
        var invalid = message.QuoteText is { Length: > 0 } quoteText && quoteText.Length > limit;
        if (!invalid && message.QuoteRich is { Count: > 0 } richTexts)
        {
            invalid = richTexts.Count > 32 || !TryGetRichQuoteLength(richTexts, limit, out _);
        }

        if (invalid)
        {
            RpcErrors.RpcErrors400.QuoteTextInvalid.ThrowRpcError();
        }
    }

    private static bool TryGetRichQuoteLength(TVector<IRichText> richTexts, int limit, out int length)
    {
        length = 0;
        long totalLength = 0;
        var pending = new Stack<(IRichText Text, int Depth)>();
        foreach (var richText in richTexts)
        {
            if (richText == null) return false;
            pending.Push((richText, 0));
        }

        var visited = 0;
        while (pending.TryPop(out var item))
        {
            if (++visited > 4096 || item.Depth > 128) return false;

            switch (item.Text)
            {
                case TTextPlain plain:
                    totalLength += plain.Text?.Length ?? 0;
                    break;
                case TTextCustomEmoji emoji:
                    totalLength += emoji.Alt?.Length ?? 0;
                    break;
                case TTextMath math:
                    totalLength += math.Source?.Length ?? 0;
                    break;
                case TTextConcat concat:
                    if (concat.Texts == null) return false;
                    foreach (var child in concat.Texts)
                    {
                        if (child == null) return false;
                        pending.Push((child, item.Depth + 1));
                    }
                    break;
                case TTextBold bold: pending.Push((bold.Text, item.Depth + 1)); break;
                case TTextItalic italic: pending.Push((italic.Text, item.Depth + 1)); break;
                case TTextUnderline underline: pending.Push((underline.Text, item.Depth + 1)); break;
                case TTextStrike strike: pending.Push((strike.Text, item.Depth + 1)); break;
                case TTextSpoiler spoiler: pending.Push((spoiler.Text, item.Depth + 1)); break;
                case TTextSubscript subscript: pending.Push((subscript.Text, item.Depth + 1)); break;
                case TTextSuperscript superscript: pending.Push((superscript.Text, item.Depth + 1)); break;
                case TTextFixed fixedText: pending.Push((fixedText.Text, item.Depth + 1)); break;
                case TTextUrl url: pending.Push((url.Text, item.Depth + 1)); break;
                case TTextEmail email: pending.Push((email.Text, item.Depth + 1)); break;
                case TTextPhone phone: pending.Push((phone.Text, item.Depth + 1)); break;
                case TTextAutoUrl autoUrl: pending.Push((autoUrl.Text, item.Depth + 1)); break;
                case TTextAutoEmail autoEmail: pending.Push((autoEmail.Text, item.Depth + 1)); break;
                case TTextAutoPhone autoPhone: pending.Push((autoPhone.Text, item.Depth + 1)); break;
                case TTextMentionName mentionName: pending.Push((mentionName.Text, item.Depth + 1)); break;
                case TTextMention mention: pending.Push((mention.Text, item.Depth + 1)); break;
                case TTextHashtag hashtag: pending.Push((hashtag.Text, item.Depth + 1)); break;
                case TTextCashtag cashtag: pending.Push((cashtag.Text, item.Depth + 1)); break;
                case TTextBotCommand botCommand: pending.Push((botCommand.Text, item.Depth + 1)); break;
                case TTextBankCard bankCard: pending.Push((bankCard.Text, item.Depth + 1)); break;
                case TTextTonAddress tonAddress: pending.Push((tonAddress.Text, item.Depth + 1)); break;
                case TTextMarked marked: pending.Push((marked.Text, item.Depth + 1)); break;
                case TTextDiff diff: pending.Push((diff.Text, item.Depth + 1)); break;
                case TTextButton button: pending.Push((button.Text, item.Depth + 1)); break;
                case TTextAnchor anchor: pending.Push((anchor.Text, item.Depth + 1)); break;
                case TTextDate date: pending.Push((date.Text, item.Depth + 1)); break;
                case TTextEmpty:
                    break;
                default:
                    return false;
            }

            if (totalLength > limit) return false;
        }

        length = (int)totalLength;
        return true;
    }

    public static void Validate(string? text, int limit)
    {
        if (text != null && text.Length > limit)
        {
            RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
        }
    }
}
