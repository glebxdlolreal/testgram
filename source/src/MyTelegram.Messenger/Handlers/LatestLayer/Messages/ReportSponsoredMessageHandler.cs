using System.Text;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Feed;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Report a <a href="https://corefork.telegram.org/api/sponsored-messages">sponsored message »</a>, see <a href="https://corefork.telegram.org/api/sponsored-messages#reporting-sponsored-messages">here »</a> for more info on the full flow.
/// Possible errors
/// Code Type Description
/// 400 AD_EXPIRED The ad has expired (too old or not found).
/// 400 OPTION_INVALID Invalid option selected.
/// 400 PREMIUM_ACCOUNT_REQUIRED A premium account is required to execute this action.
/// 400 RANDOM_ID_EMPTY Random ID empty.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reportSponsoredMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportSponsoredMessageHandler(
    ISponsoredMessagesService sponsoredMessagesService,
    IUserAppService userAppService,
    IFeedSponsoredStore feedSponsoredStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportSponsoredMessage, MyTelegram.Schema.Channels.ISponsoredMessageReportResult>
{
    private const string OptionHideAllAds = "hide_ads";

    private static readonly HashSet<string> ValidFinalOptions = new(StringComparer.Ordinal)
    {
        "1",
        "other",
        "spam",
        "scam",
        "offensive",
        "spam:irrelevant",
        "spam:repetitive",
        "spam:misleading",
        "scam:phishing",
        "scam:impersonation",
        "scam:financial",
        "illegal:violence",
        "illegal:adult",
        "illegal:goods"
    };

    protected override async Task<MyTelegram.Schema.Channels.ISponsoredMessageReportResult> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReportSponsoredMessage obj)
    {
        if (obj.RandomId.IsEmpty)
        {
            RpcErrors.RpcErrors400.RandomIdEmpty.ThrowRpcError();
        }

        var randomId = obj.RandomId.ToArray();
        var feedIssued = await feedSponsoredStore.IsIssuedAsync(input.UserId, randomId, CurrentDate);
        var ad = feedIssued ? new SponsoredAdResolution(SponsoredAdKind.Message, true, true) :
            await sponsoredMessagesService.ResolveActiveAdAsync(randomId, CurrentDate);
        if (ad == null || !ad.IsActive || !ad.CanReport)
        {
            RpcErrors.RpcErrors400.AdExpired.ThrowRpcError();
        }

        if (obj.Option.IsEmpty)
        {
            return new TSponsoredMessageReportResultChooseOption
            {
                Title = "Report Ad",
                Options = new TVector<ISponsoredMessageReportOption>(
                    CreateOption("I don't like it", "1"),
                    CreateOption("Spam or irrelevant", "cat:spam"),
                    CreateOption("Fraud or scam", "cat:scam"),
                    CreateOption("Illegal or offensive content", "cat:illegal"),
                    CreateOption("Remove all ads", OptionHideAllAds),
                    CreateOption("Other", "other"))
            };
        }

        var optionText = Encoding.UTF8.GetString(obj.Option.Span);

        switch (optionText)
        {
            case "cat:spam":
                return new TSponsoredMessageReportResultChooseOption
                {
                    Title = "Spam or irrelevant",
                    Options = new TVector<ISponsoredMessageReportOption>(
                        CreateOption("Irrelevant ad", "spam:irrelevant"),
                        CreateOption("Repetitive or annoying", "spam:repetitive"),
                        CreateOption("Misleading link", "spam:misleading"))
                };

            case "cat:scam":
                return new TSponsoredMessageReportResultChooseOption
                {
                    Title = "Fraud or scam",
                    Options = new TVector<ISponsoredMessageReportOption>(
                        CreateOption("Phishing or fake giveaway", "scam:phishing"),
                        CreateOption("Impersonation", "scam:impersonation"),
                        CreateOption("Financial scam", "scam:financial"))
                };

            case "cat:illegal":
                return new TSponsoredMessageReportResultChooseOption
                {
                    Title = "Illegal or offensive content",
                    Options = new TVector<ISponsoredMessageReportOption>(
                        CreateOption("Violence or hate speech", "illegal:violence"),
                        CreateOption("Adult content", "illegal:adult"),
                        CreateOption("Illegal goods or services", "illegal:goods"))
                };

            case OptionHideAllAds:
            {
                var selfUser = await userAppService.GetAsync(input.UserId);
                if (selfUser?.Premium != true)
                {
                    RpcErrors.RpcErrors400.PremiumAccountRequired.ThrowRpcError();
                }

                await sponsoredMessagesService.SetSponsoredEnabledForUserAsync(input.UserId, false);
                if (feedIssued)
                    await feedSponsoredStore.RecordReportAsync(input.UserId, randomId, OptionHideAllAds, CurrentDate);
                else
                    await sponsoredMessagesService.RecordReportAsync(input.UserId, randomId, ad!.Kind, OptionHideAllAds, true, CurrentDate);

                return new TSponsoredMessageReportResultAdsHidden();
            }
        }

        if (!ValidFinalOptions.Contains(optionText))
        {
            RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
        }

        if (feedIssued)
            await feedSponsoredStore.RecordReportAsync(input.UserId, randomId, optionText, CurrentDate);
        else
            await sponsoredMessagesService.RecordReportAsync(input.UserId, randomId, ad!.Kind, optionText, true, CurrentDate);

        return new TSponsoredMessageReportResultReported();
    }

    private static TSponsoredMessageReportOption CreateOption(string text, string optionCode) =>
        new() { Text = text, Option = Encoding.UTF8.GetBytes(optionCode) };
}
