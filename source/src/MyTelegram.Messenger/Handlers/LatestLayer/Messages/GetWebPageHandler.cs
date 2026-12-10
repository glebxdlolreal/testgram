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
internal sealed class GetWebPageHandler(
    IWebPageScraperService webPageScraperService,
    IUserConverterService? userConverterService = null,
    IChatConverterService? chatConverterService = null)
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
        var (users, chats) = await LoadReferencedPeersAsync(input, webPage);

        return new MyTelegram.Schema.Messages.TWebPage
        {
            Webpage = webPage ?? new TWebPageEmpty { Id = 0, Url = obj.Url },
            Users = users,
            Chats = chats
        };
    }

    private async Task<(TVector<IUser> Users, TVector<IChat> Chats)> LoadReferencedPeersAsync(
        IRequestInput input,
        MyTelegram.Schema.IWebPage? webPage)
    {
        var users = new TVector<IUser>();
        var chats = new TVector<IChat>();
        if (webPage is not Schema.TWebPage)
        {
            return (users, chats);
        }

        var (userIds, channelIds) = WebPagePeerCollector.Collect(webPage);
        if (userIds.Count > 0 && userConverterService != null)
        {
            var resolvedUsers = await userConverterService.GetUserListAsync(input, userIds.ToList(), false, false);
            foreach (var u in resolvedUsers)
            {
                users.Add(u);
            }
        }

        if (channelIds.Count > 0 && chatConverterService != null)
        {
            var resolvedChats = await chatConverterService.GetChannelListAsync(input, channelIds.ToList());
            foreach (var c in resolvedChats)
            {
                chats.Add(c);
            }
        }

        return (users, chats);
    }
}
