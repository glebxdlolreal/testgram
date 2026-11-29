using MongoDB.Driver;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Withdraw funds from a channel or bot's <a href="https://corefork.telegram.org/api/stars#withdrawing-revenue">star balance »</a>.
/// Possible errors
/// Code Type Description
/// 400 BALANCE_TOO_LOW The transaction cannot be completed because the current balance is too low.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PASSWORD_HASH_INVALID The provided password hash is invalid.
/// 400 PASSWORD_MISSING You must enable 2FA before executing this operation.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsRevenueWithdrawalUrl"/> </c></para>
/// </summary>
/// <remarks>
/// The withdrawal itself is carried out on Fragment, which converts the Stars to Gram and pays them
/// out. This server has no Fragment connection, so once every documented check has passed the call
/// fails with <c>UNSUPPORTED</c> and nothing is debited; <c>starsRevenueStatus.withdrawal_enabled</c>
/// is never set for the same reason (<see cref="ChannelRevenueHelper.WithdrawalEnabled"/>).
/// </remarks>
internal sealed class GetStarsRevenueWithdrawalUrlHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    ITwoFactorService twoFactorService,
    IAppConfigHelper appConfigHelper,
    ILogger<GetStarsRevenueWithdrawalUrlHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsRevenueWithdrawalUrl, MyTelegram.Schema.Payments.IStarsRevenueWithdrawalUrl>
{
    protected override async Task<MyTelegram.Schema.Payments.IStarsRevenueWithdrawalUrl> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsRevenueWithdrawalUrl obj)
    {
        // Only the owner may withdraw: the caller's own wallet, a bot they own, or a channel they created.
        var wallet = await StarsLedgerQuery.ResolveWalletAsync(input, obj.Peer, obj.Ton, peerHelper, queryProcessor, mongoDatabase);
        if (wallet.Kind == StarsWalletKind.Channel)
        {
            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(wallet.PeerId));
            if (channel?.CreatorId != input.UserId)
            {
                RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
            }
        }

        await CheckPasswordAsync(input.UserId, obj.Password);

        var balance = await StarsLedgerQuery.GetBalanceAsync(mongoDatabase, wallet);
        var current = balance switch
        {
            TStarsAmount stars => stars.Amount,
            TStarsTonAmount ton => ton.Amount,
            _ => 0
        };
        var amount = obj.Amount ?? current;
        if (amount <= 0 || amount > current)
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        // https://corefork.telegram.org/api/config#stars-revenue-withdrawal-min
        if (!obj.Ton && amount < appConfigHelper.GetInt32Value("stars_revenue_withdrawal_min", 1000))
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        logger.LogInformation(
            "Revenue withdrawal refused, no Fragment connection: userId={UserId} peerId={PeerId} kind={Kind} ton={Ton} amount={Amount}",
            input.UserId, wallet.PeerId, wallet.Kind, obj.Ton, amount);
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }

    /// <summary>
    /// The current account's 2FA password, as an SRP proof, is required: without 2FA set up the
    /// method answers <c>PASSWORD_MISSING</c>, and an absent or wrong proof <c>PASSWORD_HASH_INVALID</c>.
    /// </summary>
    private async Task CheckPasswordAsync(long userId, IInputCheckPasswordSRP? password)
    {
        if (await twoFactorService.GetPasswordAsync(userId) == null)
        {
            RpcErrors.RpcErrors400.PasswordMissing.ThrowRpcError();
        }

        if (password is not TInputCheckPasswordSRP srp ||
            await twoFactorService.GetUserIdBySrpIdAsync(srp.SrpId) != userId ||
            !await twoFactorService.VerifySrpAsync(userId, srp.SrpId, srp.A.ToArray(), srp.M1.ToArray()))
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
        }
    }
}