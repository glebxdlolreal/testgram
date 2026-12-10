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
        if (replyTo is TInputReplyToMessage { QuoteText: { Length: > 0 } quoteText } &&
            quoteText.Length > GetQuoteLimit(appConfigHelper))
        {
            RpcErrors.RpcErrors400.QuoteTextInvalid.ThrowRpcError();
        }
    }

    public static void Validate(string? text, int limit)
    {
        if (text != null && text.Length > limit)
        {
            RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
        }
    }
}
