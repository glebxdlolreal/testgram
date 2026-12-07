using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Change the chat theme of a certain chat, see <a href="https://corefork.telegram.org/api/themes#chat-themes">here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 EMOJI_INVALID The specified theme emoji is invalid.
/// 400 EMOJI_NOT_MODIFIED The theme wasn't changed.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 STARGIFT_SLUG_INVALID The specified gift slug is invalid.
/// 400 THEME_INVALID The specified theme is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setChatTheme"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetChatThemeHandler(IChatThemeService chatThemeService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSetChatTheme, MyTelegram.Schema.IUpdates>
{
    protected override Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestSetChatTheme obj)
    {
        return chatThemeService.SetChatThemeAsync(input, obj.Peer, obj.Theme);
    }
}
