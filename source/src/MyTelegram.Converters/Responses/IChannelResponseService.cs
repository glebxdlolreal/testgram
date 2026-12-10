namespace MyTelegram.Converters.Responses;

public interface IChannelResponseService
{
    TChannel ToLayeredData(TChannel latestLayerData, int layer);
}