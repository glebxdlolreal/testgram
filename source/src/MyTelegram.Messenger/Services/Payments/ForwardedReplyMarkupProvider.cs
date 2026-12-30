using MyTelegram.Domain.Shared;

namespace MyTelegram.Messenger.Services.Payments;

/// <summary>
/// What a forwarded invoice keeps of its keyboard. An invoice sent with a <c>start_param</c> is not
/// paid from a forwarded copy: the copy's Pay button becomes a URL button that deep-links to the bot
/// with that parameter, keeping the button's text (<c>https://t.me/PremiumBot?start=1</c> under a
/// forwarded @PremiumBot invoice, measured on real Telegram 2026-10-31). Every other forwarded message
/// is sent without a keyboard, as before.
/// See https://corefork.telegram.org/bots/api#sendinvoice (start_parameter)
/// </summary>
public sealed class ForwardedReplyMarkupProvider(
    IUserAppService userAppService,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? serverOptions = null)
    : IForwardedReplyMarkupProvider, ITransientDependency
{
    public Task<IReplyMarkup?> GetForwardedReplyMarkupAsync(MessageItem original) =>
        GetForwardedReplyMarkupAsync(original.SenderUserId, original.Media, original.ReplyMarkup);

    public async Task<IReplyMarkup?> GetForwardedReplyMarkupAsync(long senderUserId, IMessageMedia? media,
        IReplyMarkup? replyMarkup)
    {
        if (media is not TMessageMediaInvoice { StartParam: { Length: > 0 } startParam } ||
            replyMarkup is not TReplyInlineMarkup { Rows.Count: > 0 } markup)
        {
            return null;
        }

        var buy = markup.Rows.SelectMany(row => row.Buttons ?? [])
            .OfType<TKeyboardInlineButton>()
            .FirstOrDefault(b => b.Type is TInlineButtonTypeBuy);
        if (buy == null)
        {
            return null;
        }

        var bot = await userAppService.GetAsync(senderUserId);
        if (bot is not { Bot: true } || string.IsNullOrEmpty(bot.UserName))
        {
            return null;
        }

        return new TReplyInlineMarkup
        {
            Rows = new TVector<IKeyboardInlineButtonRow>(new TKeyboardInlineButtonRow
            {
                Buttons = new TVector<IKeyboardInlineButton>(new TKeyboardInlineButton
                {
                    Text = buy.Text,
                    Style = buy.Style,
                    Type = new TInlineButtonTypeUrl
                    {
                        Url = TelegramDeepLinkHelper.GetBotStartLink(
                            bot.UserName,
                            Uri.EscapeDataString(startParam),
                            serverOptions?.CurrentValue.JoinChatDomain)
                    }
                })
            })
        };
    }
}
