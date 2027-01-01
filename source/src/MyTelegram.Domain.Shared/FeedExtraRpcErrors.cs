namespace MyTelegram;

/// <summary>RPC errors used by the server-side feed extension.</summary>
public static class FeedExtraRpcErrors
{
    public static readonly RpcError InterestCategoryInvalid = new(400, "INTEREST_CATEGORY_INVALID");
}
