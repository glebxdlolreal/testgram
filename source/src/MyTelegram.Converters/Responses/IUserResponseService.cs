namespace MyTelegram.Converters.Responses;

public interface IUserResponseService
{
    TUser ToLayeredData(TUser latestLayerData, int layer);
}