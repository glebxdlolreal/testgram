namespace MyTelegram.Core;

public static class InternalPushRoute
{
    public static string Key(long authKeyId, long sessionId) => $"push:route:{authKeyId:x16}:{sessionId:x16}";
}
