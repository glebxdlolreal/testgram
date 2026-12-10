using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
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
    ILogger<GetStarsRevenueWithdrawalUrlHandler> logger,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? options = null,
    IAccessHashHelper2? accessHashHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsRevenueWithdrawalUrl, MyTelegram.Schema.Payments.IStarsRevenueWithdrawalUrl>
{
    private const int DefaultMinAgeSeconds = 86_400;

    protected override async Task<MyTelegram.Schema.Payments.IStarsRevenueWithdrawalUrl> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsRevenueWithdrawalUrl obj)
    {
        // Telegram-iOS preflight checks 2FA/session readiness by calling with peer=inputPeerEmpty
        // and password=inputCheckPasswordEmpty before asking the user for their password.
        // Run the 2FA checks first for that preflight shape so iOS gets PASSWORD_MISSING /
        // PASSWORD_TOO_FRESH_%d / SESSION_TOO_FRESH_%d / PASSWORD_HASH_INVALID instead of PEER_ID_INVALID.
        if (obj.Peer is null or TInputPeerEmpty)
        {
            await CheckPasswordAndFreshnessAsync(input, obj.Password);
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (accessHashHelper != null && obj.Peer is not TInputPeerSelf)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        }

        // Only the owner may withdraw: the caller's own wallet, a bot they own, or a channel they created.
        var wallet = await StarsLedgerQuery.ResolveWalletAsync(
            input,
            obj.Peer,
            obj.Ton,
            peerHelper,
            queryProcessor,
            mongoDatabase,
            rejectMegagroupForTon: true);
        if (wallet.Kind == StarsWalletKind.Channel)
        {
            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(wallet.PeerId));
            if (channel?.CreatorId != input.UserId)
            {
                RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
            }
        }

        await CheckPasswordAndFreshnessAsync(input, obj.Password);

        var balance = await StarsLedgerQuery.GetBalanceAsync(mongoDatabase, wallet);
        var current = balance switch
        {
            TStarsAmount stars => stars.Amount,
            TStarsTonAmount ton => ton.Amount,
            _ => 0
        };

        long amount;
        if (obj.Ton)
        {
            if (obj.Amount is < 0)
            {
                RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
            }

            // TDLib sends flags=AMOUNT_MASK, ton=true, amount=0 to withdraw the full TON balance.
            amount = obj.Amount is > 0 ? obj.Amount.Value : current;
        }
        else
        {
            amount = obj.Amount ?? current;
        }

        if (amount <= 0 || amount > current)
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        // https://corefork.telegram.org/api/config#stars-revenue-withdrawal-min
        // https://corefork.telegram.org/api/config#stars-revenue-withdrawal-max
        if (!obj.Ton)
        {
            var minStars = appConfigHelper.GetInt32Value("stars_revenue_withdrawal_min", 1000);
            var maxStars = appConfigHelper.GetInt32Value("stars_revenue_withdrawal_max", 25_000_000);
            if (amount < minStars || amount > maxStars)
            {
                RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
            }
        }

        var configuredUrl = options?.CurrentValue.Stars.WithdrawalUrl;
        if (!string.IsNullOrWhiteSpace(configuredUrl) &&
            appConfigHelper.GetBoolValue("channel_revenue_withdrawal_enabled", true))
        {
            var currency = obj.Ton ? ChannelRevenueHelper.TonCurrency : ChannelRevenueHelper.StarsCurrency;
            var txId = StarsBalanceHelper.NewTransactionId();
            var nowUnix = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var url = configuredUrl
                .Replace("{peer_id}", wallet.PeerId.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{currency}", currency, StringComparison.OrdinalIgnoreCase)
                .Replace("{amount}", amount.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{tx_id}", txId, StringComparison.OrdinalIgnoreCase);

            // Atomically debit/hold the withdrawn amount and record a pending withdrawal transaction
            // so concurrent withdrawal requests cannot double-spend the balance.
            if (wallet.Kind == StarsWalletKind.Channel)
            {
                try
                {
                    await ChannelRevenueHelper.DebitAsync(
                        mongoDatabase,
                        wallet.PeerId,
                        currency,
                        amount,
                        peerKind: StarsTransactionPeerKind.Fragment,
                        pending: true,
                        transactionDate: nowUnix,
                        transactionUrl: url,
                        transactionId: txId);
                }
                catch (InvalidOperationException)
                {
                    RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
                }

                if (!obj.Ton)
                {
                    await StarsBalanceHelper.AddTransactionAsync(
                        mongoDatabase,
                        wallet.PeerId,
                        -amount,
                        peerKind: StarsTransactionPeerKind.Fragment,
                        pending: true,
                        transactionDate: nowUnix,
                        transactionUrl: url,
                        transactionId: txId);
                }
            }
            else if (obj.Ton)
            {
                await TonBalanceHelper.DebitOrThrowAsync(mongoDatabase, wallet.PeerId, amount);
                await TonBalanceHelper.AddTransactionAsync(
                    mongoDatabase,
                    wallet.PeerId,
                    -amount,
                    peerKind: StarsTransactionPeerKind.Fragment,
                    pending: true,
                    transactionDate: nowUnix,
                    transactionUrl: url,
                    transactionId: txId);
            }
            else
            {
                await StarsBalanceHelper.DebitOrThrowAsync(mongoDatabase, wallet.PeerId, amount);
                await StarsBalanceHelper.AddTransactionAsync(
                    mongoDatabase,
                    wallet.PeerId,
                    -amount,
                    peerKind: StarsTransactionPeerKind.Fragment,
                    pending: true,
                    transactionDate: nowUnix,
                    transactionUrl: url,
                    transactionId: txId);
            }

            return new TStarsRevenueWithdrawalUrl { Url = url };
        }

        logger.LogInformation(
            "Revenue withdrawal refused, no Fragment connection: userId={UserId} peerId={PeerId} kind={Kind} ton={Ton} amount={Amount}",
            input.UserId, wallet.PeerId, wallet.Kind, obj.Ton, amount);
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }

    /// <summary>
    /// Enforces 2FA setup (<c>PASSWORD_MISSING</c>), password freshness (<c>PASSWORD_TOO_FRESH_%d</c>),
    /// session freshness (<c>SESSION_TOO_FRESH_%d</c>), SRP session validity (<c>SRP_ID_INVALID</c>),
    /// and SRP proof verification (<c>PASSWORD_HASH_INVALID</c>).
    /// </summary>
    private async Task CheckPasswordAndFreshnessAsync(IRequestInput input, IInputCheckPasswordSRP? password)
    {
        var stored = await twoFactorService.GetPasswordAsync(input.UserId);
        if (stored == null)
        {
            RpcErrors.RpcErrors400.PasswordMissing.ThrowRpcError();
        }

        var minPasswordAge = options?.CurrentValue.Stars.WithdrawalMinPasswordAgeSeconds ?? DefaultMinAgeSeconds;
        if (minPasswordAge > 0 && stored!.PasswordUpdatedAt is { } updatedAt)
        {
            var elapsed = (DateTime.UtcNow - updatedAt).TotalSeconds;
            if (elapsed < minPasswordAge)
            {
                var secondsLeft = Math.Max(1, (int)Math.Ceiling(minPasswordAge - elapsed));
                RpcErrors.RpcErrors400.PasswordTooFreshX.ThrowRpcError(secondsLeft);
            }
        }

        var minSessionAge = options?.CurrentValue.Stars.WithdrawalMinSessionAgeSeconds ?? DefaultMinAgeSeconds;
        if (minSessionAge > 0 && input.PermAuthKeyId != 0)
        {
            var device = await queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
            if (device != null && device.DateCreated > 0)
            {
                var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var elapsed = now - device.DateCreated;
                if (elapsed < minSessionAge)
                {
                    var secondsLeft = Math.Max(1, minSessionAge - elapsed);
                    RpcErrors.RpcErrors400.SessionTooFreshX.ThrowRpcError(secondsLeft);
                }
            }
        }

        if (password is not TInputCheckPasswordSRP srp)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
            return;
        }

        if (await twoFactorService.GetUserIdBySrpIdAsync(srp.SrpId) != input.UserId)
        {
            RpcErrors.RpcErrors400.SrpIdInvalid.ThrowRpcError();
        }

        if (!await twoFactorService.VerifySrpAsync(input.UserId, srp.SrpId, srp.A.ToArray(), srp.M1.ToArray()))
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
        }
    }
}