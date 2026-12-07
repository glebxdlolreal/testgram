using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Obtain info about <a href="https://corefork.telegram.org/api/stars#balance-and-transaction-history">Telegram Star transactions »</a> using specific transaction IDs.
/// An <c>inputStarsTransaction</c> with <c>refund</c> set names the refund of that transaction rather than the charge itself.
/// Possible errors
/// Code Type Description
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsTransactionsByID"/> </c></para>
/// </summary>
internal sealed class GetStarsTransactionsByIDHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IAccessHashHelper2? accessHashHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsTransactionsByID, IStarsStatus>
{
    protected override async Task<IStarsStatus> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsTransactionsByID obj)
    {
        if (accessHashHelper != null && obj.Peer is not (null or TInputPeerEmpty or TInputPeerSelf))
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        }

        var wallet = await StarsLedgerQuery.ResolveWalletAsync(
            input,
            obj.Peer,
            obj.Ton,
            peerHelper,
            queryProcessor,
            mongoDatabase,
            rejectMegagroupForTon: true);

        if (obj.Id == null || obj.Id.Count == 0)
        {
            RpcErrors.RpcErrors400.TransactionIdInvalid.ThrowRpcError();
        }

        var ids = new List<(string Id, bool Refund)>(obj.Id!.Count);
        foreach (var item in obj.Id)
        {
            if (item is not TInputStarsTransaction inputTx || string.IsNullOrWhiteSpace(inputTx.Id))
            {
                RpcErrors.RpcErrors400.TransactionIdInvalid.ThrowRpcError();
                return null!;
            }

            ids.Add((inputTx.Id, inputTx.Refund));
        }

        return await StarsLedgerQuery.GetStatusAsync(mongoDatabase, input, wallet,
            new StarsLedgerFilter { Ids = ids },
            userConverterService, chatConverterService);
    }
}
