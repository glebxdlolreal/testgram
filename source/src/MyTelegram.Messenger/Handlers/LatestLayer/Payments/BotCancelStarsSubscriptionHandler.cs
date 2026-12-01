using MyTelegram.Messenger.Services.StarsSubscriptions;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Cancel a <a href="https://corefork.telegram.org/api/subscriptions#bot-subscriptions">bot subscription</a>
/// Possible errors
/// Code Type Description
/// 400 CHARGE_ID_INVALID The specified charge_id is invalid.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// 400 SUBSCRIPTION_NOT_MODIFIED The subscription was not modified (returned by Telegram for a repeated
/// cancel, see https://github.com/kurigram-org/kurigram/issues/423; not yet in the generated RpcErrors).
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.botCancelStarsSubscription"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]. errors.json lists the method as user-only, but only a bot can own
/// a charge_id (tdlib's editUserStarSubscription is CHECK_IS_BOT()); the session-server image is patched
/// so bots get here at all, see build/docker/session-server/patch-user-only-handlers.py.
/// </remarks>
internal sealed class BotCancelStarsSubscriptionHandler(
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IStarsSubscriptionService starsSubscriptionService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestBotCancelStarsSubscription, IBool>
{
    internal static readonly RpcError SubscriptionNotModified = new(400, "SUBSCRIPTION_NOT_MODIFIED");

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Payments.RequestBotCancelStarsSubscription obj)
    {
        var caller = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (caller is not { Bot: true })
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (string.IsNullOrEmpty(obj.ChargeId))
        {
            RpcErrors.RpcErrors400.ChargeIdInvalid.ThrowRpcError();
        }

        var subscriberPeer = peerHelper.GetPeer(obj.UserId, input.UserId);
        if (subscriberPeer is not { PeerType: PeerType.User, PeerId: > 0 } ||
            await queryProcessor.ProcessAsync(new GetUserByIdQuery(subscriberPeer.PeerId)) == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        // Scoped to the calling bot, so one bot cannot end another bot's subscription.
        var subscription = await starsSubscriptionService.GetBotSubscriptionByChargeAsync(
            input.UserId, subscriberPeer!.PeerId, obj.ChargeId);

        if (subscription == null)
        {
            RpcErrors.RpcErrors400.ChargeIdInvalid.ThrowRpcError();
        }

        // Cancelling an already bot-cancelled subscription, or restoring one the bot never cancelled.
        if (subscription!.BotCanceled != obj.Restore)
        {
            throw new RpcException(SubscriptionNotModified);
        }

        // `restore` un-cancels; the paid-for period keeps running either way until until_date.
        await starsSubscriptionService.SetBotCanceledAsync(subscription!.Id, !obj.Restore);

        return new TBoolTrue();
    }
}