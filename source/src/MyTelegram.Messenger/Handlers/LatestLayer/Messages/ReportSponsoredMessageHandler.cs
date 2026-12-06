using System.Text;
using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Report a <a href="https://corefork.telegram.org/api/sponsored-messages">sponsored message »</a>, see <a href="https://corefork.telegram.org/api/sponsored-messages#reporting-sponsored-messages">here »</a> for more info on the full flow.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reportSponsoredMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportSponsoredMessageHandler(
    ISponsoredMessagesService sponsoredMessagesService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportSponsoredMessage, MyTelegram.Schema.Channels.ISponsoredMessageReportResult>
{
    protected override async Task<MyTelegram.Schema.Channels.ISponsoredMessageReportResult> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReportSponsoredMessage obj)
    {
        if (obj.RandomId.IsEmpty)
        {
            RpcErrors.RpcErrors400.RandomIdEmpty.ThrowRpcError();
        }

        if (obj.Option.IsEmpty)
        {
            return new TSponsoredMessageReportResultChooseOption
            {
                Title = "Report Ad",
                Options = new TVector<ISponsoredMessageReportOption>(
                    new TSponsoredMessageReportOption { Text = "Spam or irrelevant", Option = Encoding.UTF8.GetBytes("spam") },
                    new TSponsoredMessageReportOption { Text = "Fraud or scam", Option = Encoding.UTF8.GetBytes("scam") },
                    new TSponsoredMessageReportOption { Text = "Inappropriate content", Option = Encoding.UTF8.GetBytes("offensive") },
                    new TSponsoredMessageReportOption { Text = "Other", Option = Encoding.UTF8.GetBytes("other") })
            };
        }

        var optionText = Encoding.UTF8.GetString(obj.Option.Span);
        await sponsoredMessagesService.RecordInteractionAsync(
            input.UserId,
            "report",
            obj.RandomId.ToArray(),
            option: optionText,
            CurrentDate);

        return new TSponsoredMessageReportResultReported();
    }
}