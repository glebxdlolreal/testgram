using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Get the current <a href="https://corefork.telegram.org/api/stars">Telegram Stars balance</a> of the current account (with peer=<a href="https://corefork.telegram.org/constructor/inputPeerSelf">inputPeerSelf</a>), or the stars balance of the bot or channel specified in <code>peer</code>.
/// The result also carries the last 5 transactions, see <a href="https://corefork.telegram.org/api/stars#balance-and-transaction-history">here »</a>.
/// Possible errors
/// Code Type Description
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsStatus"/> </c></para>
/// </summary>
internal sealed class GetStarsStatusHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsStatus, IStarsStatus>
{
    protected override async Task<IStarsStatus> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsStatus obj)
    {
        // inputPeerSelf and an explicit self user id both mean "my own wallet" — the client sends
        // either form depending on the screen.
        var wallet = await StarsLedgerQuery.ResolveWalletAsync(input, obj.Peer, obj.Ton, peerHelper, queryProcessor, mongoDatabase);
        return await StarsLedgerQuery.GetStatusAsync(mongoDatabase, input, wallet,
            new StarsLedgerFilter { Limit = StarsLedgerQuery.StatusHistoryLimit },
            userConverterService, chatConverterService);
    }
}
