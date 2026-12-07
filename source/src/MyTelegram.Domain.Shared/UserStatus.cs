namespace MyTelegram;

public class UserStatus(
    long userId,
    bool online)
{
    public DateTime LastUpdateDate { get; private set; } = DateTime.UtcNow;
    public bool Online { get; private set; } = online;

    public long UserId { get; private set; } = userId;

    public void UpdateStatus(bool online)
    {
        var wasOnline = Online;
        Online = online;
        if (online || wasOnline)
        {
            LastUpdateDate = DateTime.UtcNow;
        }
    }

    public void ApplyRemote(DateTime lastOnlineUtc, bool online)
    {
        if (lastOnlineUtc >= LastUpdateDate)
        {
            LastUpdateDate = lastOnlineUtc;
            Online = online;
        }
    }

    public void SetLastOnline(DateTime lastOnline)
    {
        LastUpdateDate = lastOnline;
    }
}