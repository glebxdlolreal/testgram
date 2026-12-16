using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.Payments;

/// <summary>
/// <c>inputInvoiceBusinessBotTransferStars</c>: moves Stars from a business account to the business bot
/// connected to it. Both <c>payments.getPaymentForm</c> and <c>payments.sendStarsForm</c> arrive wrapped
/// in <c>invokeWithBusinessConnection</c>, so the request runs as the business account and the bot is
/// the one holding the connection (<c>bot</c> is normally <c>inputUserSelf</c>, i.e. that bot).
/// See https://corefork.telegram.org/api/stars#transferring-stars-from-a-business-account-to-the-business-bot
/// </summary>
public static class BusinessBotStarsTransfer
{
    public const string Title = "Transfer Stars";

    /// <summary>The bot receiving the Stars; anything but the connection's own bot is <c>BOT_INVALID</c>.</summary>
    public static long ResolveBot(IRequestInput input, TInputInvoiceBusinessBotTransferStars invoice)
    {
        var botId = BusinessConnectionScope.CurrentBotId;
        if (botId is not > 0)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        var named = invoice.Bot switch
        {
            TInputUserSelf => botId,
            TInputUser user => user.UserId,
            TInputUserFromMessage fromMessage => fromMessage.UserId,
            _ => null
        };
        if (named != botId || botId == input.UserId)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        if (invoice.Stars <= 0)
        {
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
        }

        return botId!.Value;
    }

    public static async Task<Schema.Payments.IPaymentResult> TransferAsync(IMongoDatabase mongoDatabase,
        IObjectMessageSender objectMessageSender, IRequestInput input, TInputInvoiceBusinessBotTransferStars invoice, long formId)
    {
        var botId = ResolveBot(input, invoice);

        await PaidMediaPaymentForms.ConsumeAndDebitAsync(mongoDatabase, input.UserId, formId,
            PaidMediaPaymentForms.BusinessTransfer(botId), invoice.Stars);
        await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, botId, invoice.Stars);

        var transactionId = StarsBalanceHelper.NewTransactionId();
        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -invoice.Stars,
            peerUserId: botId, businessTransfer: true, transactionId: transactionId);
        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, botId, invoice.Stars,
            peerUserId: input.UserId, businessTransfer: true, transactionId: transactionId);

        // The payer's updateStarsBalance is pushed by SendStarsFormHandler for every Stars checkout.
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, botId);
        await BalancePushHelper.PushBotRevenueStatusAsync(objectMessageSender, mongoDatabase, botId, ChannelRevenueHelper.StarsCurrency);

        return new Schema.Payments.TPaymentResult
        {
            Updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = DateTime.UtcNow.ToTimestamp(),
                Seq = 0
            }
        };
    }
}
