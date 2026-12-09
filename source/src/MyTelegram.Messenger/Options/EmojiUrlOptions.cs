namespace MyTelegram.Messenger.Options;

/// <summary>
/// Configuration for <c>messages.getEmojiURL</c> translation platform links.
/// See https://corefork.telegram.org/method/messages.getEmojiURL
/// </summary>
public class EmojiUrlOptions
{
    public const string SectionName = "App:EmojiUrl";

    /// <summary>
    /// Base URL of the translation platform (without trailing slash).
    /// Defaults to <c>https://translations.telegram.org</c>.
    /// </summary>
    public string BaseUrl { get; set; } = "https://translations.telegram.org";
}
