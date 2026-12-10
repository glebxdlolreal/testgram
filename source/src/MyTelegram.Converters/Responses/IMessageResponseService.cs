using System.Diagnostics.CodeAnalysis;

namespace MyTelegram.Converters.Responses;

public interface IMessageResponseService
{
    TMessage ToLayeredData(TMessage latestLayerData, int layer);
    TMessageService ToLayeredData(TMessageService latestLayerData, int layer);

    [return: NotNullIfNotNull(nameof(message))]
    IMessage? ToLayeredData(IMessage? message, int layer);
}