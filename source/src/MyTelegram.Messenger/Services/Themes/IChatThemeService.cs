namespace MyTelegram.Messenger.Services.Themes;

/// <summary>
/// Manages emoji chat themes (<c>account.getChatThemes</c>), collectible gift chat themes
/// (<c>account.getUniqueGiftChatThemes</c>), per-chat theme assignment (<c>messages.setChatTheme</c>),
/// and reading active chat themes for <c>userFull.theme</c>, <c>chatFull.theme_emoticon</c>, and
/// <c>channelFull.theme_emoticon</c>.
/// <para>See https://corefork.telegram.org/api/themes#chat-themes</para>
/// </summary>
public interface IChatThemeService
{
    Task<MyTelegram.Schema.Account.IThemes> GetChatThemesAsync(long selfUserId, long hash);

    Task<bool> IsValidEmoticonAsync(string emoticon);

    Task<MyTelegram.Schema.Account.IChatThemes> GetUniqueGiftChatThemesAsync(
        IRequestInput input,
        string offset,
        int limit,
        long hash);

    Task<MyTelegram.Schema.IUpdates> SetChatThemeAsync(
        IRequestInput input,
        MyTelegram.Schema.IInputPeer inputPeer,
        MyTelegram.Schema.IInputChatTheme inputTheme);

    Task<MyTelegram.Schema.IChatTheme?> GetUserChatThemeAsync(long selfUserId, long targetUserId);

    Task<string?> GetChannelThemeEmoticonAsync(long channelId);

    /// <summary>
    /// Removes a collectible gift from any chat where it is currently applied as a theme and clears
    /// its <c>theme_peer</c> (called when the gift is transferred, sold, or burned).
    /// </summary>
    Task ClearGiftThemeForGiftAsync(string giftSlug);
}
