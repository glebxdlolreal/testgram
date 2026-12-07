namespace MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Messages;

/// <summary>
/// Change the chat theme of a certain chat (Layer 132-213 constructor).
/// <para>See <a href="https://corefork.telegram.org/method/messages.setChatTheme" /></para>
/// </summary>
internal sealed class SetChatThemeHandler(
    IHandlerHelper handlerHelper,
    IRequestConverter<MyTelegram.Schema.Messages.LayerN.RequestSetChatTheme,
        MyTelegram.Schema.Messages.RequestSetChatTheme> dataConverter)
    : ForwardRequestToNewHandler<
            MyTelegram.Schema.Messages.LayerN.RequestSetChatTheme,
            MyTelegram.Schema.Messages.RequestSetChatTheme
        >(handlerHelper, dataConverter), IDistinctObjectHandler
{
}
