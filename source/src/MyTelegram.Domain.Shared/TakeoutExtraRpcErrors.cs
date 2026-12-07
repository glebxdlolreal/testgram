namespace MyTelegram;

/// <summary>
/// Documented RPC errors for Telegram Takeout API (<see href="https://corefork.telegram.org/api/takeout" />)
/// that are not present in the generated <see cref="RpcErrors" /> table.
/// </summary>
public static class TakeoutExtraRpcErrors
{
    /// <summary>
    /// Returned by <c>upload.getFile</c> for <c>inputTakeoutFileLocation</c> when there is no
    /// additional personal data to export.
    /// </summary>
    public static readonly RpcError TakeoutFileEmpty = new(400, "TAKEOUT_FILE_EMPTY");
}
