using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Returns an HTTP URL which can be used to automatically log in into translation platform and suggest new
/// <a href="https://corefork.telegram.org/api/custom-emoji#emoji-keywords">emoji keywords »</a>.
/// The URL will be valid for 30 seconds after generation.
/// Possible errors
/// Code Type Description
/// 400 LANG_CODE_INVALID The specified language code is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getEmojiURL"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed partial class GetEmojiURLHandler(IOptions<EmojiUrlOptions>? emojiUrlOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetEmojiURL, MyTelegram.Schema.IEmojiURL>
{
    private const string DefaultBaseUrl = "https://translations.telegram.org";

    [GeneratedRegex("^[a-zA-Z]{2,8}(-[a-zA-Z0-9]{1,8})*$", RegexOptions.CultureInvariant)]
    private static partial Regex LangCodeRegex();

    protected override Task<MyTelegram.Schema.IEmojiURL> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetEmojiURL obj)
    {
        var langCode = obj.LangCode?.Trim();
        if (string.IsNullOrEmpty(langCode) || langCode.Length > 35 || !LangCodeRegex().IsMatch(langCode))
        {
            RpcErrors.RpcErrors400.LangCodeInvalid.ThrowRpcError();
        }

        var normalizedLang = langCode!.ToLowerInvariant();
        var configuredBaseUrl = emojiUrlOptions?.Value?.BaseUrl?.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(configuredBaseUrl)
            ? DefaultBaseUrl
            : configuredBaseUrl.TrimEnd('/');

        return Task.FromResult<IEmojiURL>(new TEmojiURL
        {
            Url = $"{baseUrl}/{Uri.EscapeDataString(normalizedLang)}/emoji"
        });
    }
}
