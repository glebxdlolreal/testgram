using MyTelegram.Schema.Messages.LayerN;

namespace MyTelegram.Converters.Requests.LayerN.Messages;

internal sealed class SetChatThemeConverter
    : IRequestConverter<
        RequestSetChatTheme,
        Schema.Messages.RequestSetChatTheme
    >, ITransientDependency
{
    public Schema.Messages.RequestSetChatTheme ToLatestLayerData(IRequestInput request, RequestSetChatTheme obj)
    {
        return new Schema.Messages.RequestSetChatTheme
        {
            Peer = obj.Peer,
            Theme = string.IsNullOrEmpty(obj.Emoticon)
                ? new TInputChatThemeEmpty()
                : new TInputChatTheme { Emoticon = obj.Emoticon }
        };
    }
}
