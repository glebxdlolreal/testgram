namespace MyTelegram;

/// <summary>
/// Documented RPC errors from https://schema.jppgr.am/api/errors/method that predate or postdate
/// the generated <see cref="RpcErrors"/> table.
/// </summary>
public static class ProfileRpcErrors
{
    public static readonly RpcError BirthdayAlready = new(400, "BIRTHDAY_ALREADY");
    public static readonly RpcError NeedActionMissing = new(400, "NEED_ACTION_MISSING");
    public static readonly RpcError PublicBroadcastExpected = new(400, "PUBLIC_BROADCAST_EXPECTED");
    public static readonly RpcError UserBotRequired = new(400, "USER_BOT_REQUIRED");
}
