using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Fetch <a href="https://corefork.telegram.org/api/stars#balance-and-transaction-history">Telegram Stars transactions</a>.
/// The <code>inbound</code> and <code>outbound</code> flags are mutually exclusive: if none of the two are set, both incoming and outgoing transactions are fetched.
/// Possible errors
/// Code Type Description
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 SUBSCRIPTION_ID_INVALID The specified subscription_id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsTransactions"/> </c></para>
/// </summary>
internal sealed class GetStarsTransactionsHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IStarsSubscriptionService starsSubscriptionService,
    IAccessHashHelper2? accessHashHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsTransactions, IStarsStatus>
{
    protected override async Task<IStarsStatus> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsTransactions obj)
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

        // subscription_id must name a subscription this ledger is a party to: the subscriber's, or the
        // bot's / channel's that sells it. Subscriptions are Stars-only (never TON).
        // See https://corefork.telegram.org/api/subscriptions#managing-subscriptions
        if (!string.IsNullOrEmpty(obj.SubscriptionId))
        {
            if (obj.Ton)
            {
                RpcErrors.RpcErrors400.SubscriptionIdInvalid.ThrowRpcError();
            }

            var subscription = await starsSubscriptionService.GetByIdAsync(obj.SubscriptionId);
            if (subscription == null || (subscription.UserId != wallet.PeerId && subscription.PeerId != wallet.PeerId))
            {
                RpcErrors.RpcErrors400.SubscriptionIdInvalid.ThrowRpcError();
            }
        }
        return await StarsLedgerQuery.GetStatusAsync(mongoDatabase, input, wallet,
            new StarsLedgerFilter
            {
                Inbound = obj.Inbound,
                Outbound = obj.Outbound,
                Ascending = obj.Ascending,
                SubscriptionId = obj.SubscriptionId,
                Offset = obj.Offset,
                Limit = obj.Limit
            },
            userConverterService, chatConverterService);
    }
}
