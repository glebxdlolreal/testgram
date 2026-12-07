namespace MyTelegram;

/// <summary>
/// Documented RPC errors for Telegram Web Events, Mini Apps, CloudStorage, OAuth URL authorization
/// and managed bot creation (<see href="https://schema.jppgr.am/api/errors/method" />).
/// </summary>
public static class WebEventsExtraRpcErrors
{
    public static readonly RpcError BotIdInvalid = new(400, "BOT_ID_INVALID");
    public static readonly RpcError WebappReqIdInvalid = new(400, "WEBAPP_REQ_ID_INVALID");
    public static readonly RpcError UrlExpired = new(400, "URL_EXPIRED");
    public static readonly RpcError MatchCodeInvalid = new(400, "MATCH_CODE_INVALID");
    public static readonly RpcError StorageKeyInvalid = new(400, "STORAGE_KEY_INVALID");
    public static readonly RpcError StorageValueInvalid = new(400, "STORAGE_VALUE_INVALID");
    public static readonly RpcError StorageKeysLimitExceeded = new(400, "STORAGE_KEYS_LIMIT_EXCEEDED");
    public static readonly RpcError BotCreateLimitExceeded = new(400, "BOT_CREATE_LIMIT_EXCEEDED");
    public static readonly RpcError BotManagerInvalid = new(400, "BOT_MANAGER_INVALID");
}
