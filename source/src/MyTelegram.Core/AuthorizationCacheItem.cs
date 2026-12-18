namespace MyTelegram.Core;

public record AuthorizationCacheItem(long UserId, long AccessHashKeyId, int DcId = 0, long SourcePermAuthKeyId = 0)
{
    public static string GetCacheKey(string authKeyHash)
    {
        return MyCacheKey.With("authorizations", authKeyHash);
    }
}
