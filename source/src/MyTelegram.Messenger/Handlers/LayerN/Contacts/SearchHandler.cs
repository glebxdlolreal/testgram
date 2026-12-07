using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Contacts;

/// <summary>
/// Returns users and chats found by username/name substring with optional broadcasts/bots filter (Layer 226+ constructor).
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.search"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SearchHandler(
    IContactAppService contactAppService,
    ISearchConverterService searchConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.LayerN.RequestSearch, Schema.Contacts.IFound>, IDistinctObjectHandler
{
    protected override async Task<IFound> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.LayerN.RequestSearch obj)
    {
        var q = LatestLayer.Contacts.SearchHandler.NormalizeQuery(obj.Q);
        if (q.Length == 0)
        {
            RpcErrors.RpcErrors400.SearchQueryEmpty.ThrowRpcError();
        }

        if (q.Length < LatestLayer.Contacts.SearchHandler.MinQueryLength)
        {
            RpcErrors.RpcErrors400.QueryTooShort.ThrowRpcError();
        }

        var limit = obj.Limit <= 0 ? 20 : Math.Min(obj.Limit, LatestLayer.Contacts.SearchHandler.MaxSearchLimit);
        var searchResult = await contactAppService.SearchAsync(
            input.UserId,
            q,
            limit,
            onlyBroadcasts: obj.Broadcasts,
            onlyBots: obj.Bots);
        return await searchConverterService.ToFoundAsync(input, searchResult, input.Layer);
    }
}
