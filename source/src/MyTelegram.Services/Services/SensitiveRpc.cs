namespace MyTelegram.Services.Services;

internal static class SensitiveRpc
{
    // Both sides of these RPCs can carry credentials, signed requests,
    // temporary export grants or one-use bridge URLs. Inspect nested queries too.
    internal static bool ContainsSecrets(IObject? request)
    {
        while (request is IHasSubQuery wrapper)
        {
            if (request is RequestInvokeWithApnsSecret) return true;
            request = wrapper.Query;
        }
        var ns = request?.GetType().Namespace;
        return ns == typeof(Schema.Auth.RequestSignIn).Namespace ||
               ns == typeof(Schema.Wallet.RequestGetState).Namespace ||
               ns == typeof(Schema.Toncenter.RequestGetStreamingUrl).Namespace ||
               request is Schema.Account.RequestGetPassword or Schema.Account.RequestGetPasswordSettings
                   or Schema.Account.RequestUpdatePasswordSettings or Schema.Account.RequestGetTmpPassword
                   or Schema.Account.RequestDeleteAccount or Schema.Account.RequestConfirmPasswordEmail
                   or Schema.Messages.RequestEditChatCreator or Schema.Messages.RequestGetBotCallbackAnswer { Password: not null }
                   or Schema.Payments.RequestGetStarsRevenueWithdrawalUrl or Schema.Payments.RequestGetStarGiftWithdrawalUrl
                   or Schema.Payments.RequestWithdrawStarGift or Schema.Payments.RequestSendPaymentForm ||
               request is Schema.Messages.RequestAcceptUrlAuth;
    }
}
