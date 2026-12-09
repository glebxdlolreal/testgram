using MyTelegram.Messenger.Services.WebPages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get <a href="https://instantview.telegram.org/">instant view</a> page
/// Possible errors
/// Code Type Description
/// 400 WC_CONVERT_URL_INVALID WC convert URL invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getWebPage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetWebPageHandler(IWebPageScraperService webPageScraperService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetWebPage, MyTelegram.Schema.Messages.IWebPage>
{
    protected override async Task<MyTelegram.Schema.Messages.IWebPage> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetWebPage obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Url) || webPageScraperService.NormalizeUrl(obj.Url) == null)
        {
            RpcErrors.RpcErrors400.WcConvertUrlInvalid.ThrowRpcError();
        }

        var webPage = await webPageScraperService.GetWebPageAsync(obj.Url, obj.Hash, input.UserId);

        return new MyTelegram.Schema.Messages.TWebPage
        {
            Webpage = webPage ?? new TWebPageEmpty { Id = 0, Url = obj.Url },
            Users = [],
            Chats = []
        };
    }
}
