namespace MyTelegram.Services.Services;

public interface IRpcFloodLimiter
{
    Task CheckAsync(long userId, IObject request);
}
