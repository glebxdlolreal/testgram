using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.WebPages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get preview of webpage
/// Possible errors
/// Code Type Description
/// 400 ENTITY_BOUNDS_INVALID A specified <a href="https://corefork.telegram.org/api/entities#entity-length">entity offset or length</a> is invalid, see <a href="https://corefork.telegram.org/api/entities#entity-length">here »</a> for info on how to properly compute the entity offset/length.
/// 400 MESSAGE_EMPTY The provided message is empty.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getWebPagePreview"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetWebPagePreviewHandler(
    IWebPageScraperService webPageScraperService,
    IUserConverterService? userConverterService = null,
    IChatConverterService? chatConverterService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetWebPagePreview, MyTelegram.Schema.Messages.IWebPagePreview>
{
    protected override async Task<MyTelegram.Schema.Messages.IWebPagePreview> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetWebPagePreview obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Message))
        {
            RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
        }

        MessageEntityValidator.Validate(obj.Message, obj.Entities);

        var url = webPageScraperService.ExtractFirstUrl(obj.Message, obj.Entities);
        if (string.IsNullOrEmpty(url))
        {
            return new TWebPagePreview
            {
                Media = new TMessageMediaEmpty(),
                Users = [],
                Chats = []
            };
        }

        var webPage = await webPageScraperService.GetWebPageAsync(url, hash: 0, userId: input.UserId);
        IMessageMedia media = webPage is Schema.TWebPage
            ? new TMessageMediaWebPage { Webpage = webPage }
            : new TMessageMediaEmpty();

        var users = new TVector<IUser>();
        var chats = new TVector<IChat>();
        if (webPage is Schema.TWebPage)
        {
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
        }

        return new TWebPagePreview
        {
            Media = media,
            Users = users,
            Chats = chats
        };
    }
}
