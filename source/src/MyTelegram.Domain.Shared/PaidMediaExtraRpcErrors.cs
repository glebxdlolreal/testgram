namespace MyTelegram;

/// <summary>
/// Hand-written RPC errors for <a href="https://corefork.telegram.org/api/paid-media">paid media »</a>
/// that are not present in the generated <see cref="RpcErrors"/> (<c>RpcErrors.g.cs</c>).
/// Do not add these to the generated file; it is regenerated and would lose manual edits.
/// </summary>
public static class PaidMediaExtraRpcErrors
{
    /// <summary>
    /// The specified extended media vector is empty.
    /// <code>
    /// messages.sendMedia
    /// messages.editMessage
    /// </code>
    /// </summary>
    public static readonly RpcError ExtendedMediaEmpty = new(400, "EXTENDED_MEDIA_EMPTY");

    /// <summary>
    /// Paid media is not allowed for the target peer (for example, a non-bot user trying to send
    /// paid media outside a broadcast channel).
    /// <code>
    /// messages.sendMedia
    /// </code>
    /// </summary>
    public static readonly RpcError ExtendedMediaPeerInvalid = new(400, "EXTENDED_MEDIA_PEER_INVALID");
}
