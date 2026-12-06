namespace MyTelegram;

/// <summary>
/// Hand-written RPC errors for <a href="https://corefork.telegram.org/api/giveaways">giveaways »</a>
/// that are not present in the generated <see cref="RpcErrors"/> (<c>RpcErrors.g.cs</c>).
/// Do not add these to the generated file; it is regenerated and would lose manual edits.
/// </summary>
public static class GiveawayExtraRpcErrors
{
    public static readonly RpcError CountryInvalid = new(400, "COUNTRY_INVALID");

    public static readonly RpcError CountriesTooMuch = new(400, "COUNTRIES_TOO_MUCH");

    public static readonly RpcError PrizeDescriptionInvalid = new(400, "PRIZE_DESCRIPTION_INVALID");

    public static readonly RpcError GiveawayNotFound = new(400, "GIVEAWAY_NOT_FOUND");
}
