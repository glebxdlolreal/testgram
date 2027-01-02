using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.QueryHandlers.MongoDB.Messaging;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.getSponsoredMessages" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class GetSponsoredMessagesHandler(
    IFeedSponsoredStore sponsored,
    IOptions<FeedQueryOptions> options,
    IUserAppService users,
    ILogger<GetSponsoredMessagesHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestGetSponsoredMessages, MyTelegram.Schema.Messages.ISponsoredMessages>
{
    protected override async Task<MyTelegram.Schema.Messages.ISponsoredMessages> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestGetSponsoredMessages obj)
    {
        if (!options.Value.SponsoredEnabled)
        {
            logger.LogDebug("Feed sponsored messages disabled");
            return new TSponsoredMessagesEmpty();
        }
        var premium = (await users.GetAsync(input.UserId))?.Premium == true;
        var messages = await sponsored.GetAsync(input.UserId, obj.ForYou, premium, CurrentDate,
            Math.Clamp(options.Value.SponsoredMax, 1, 10));
        if (messages.Count == 0) return new TSponsoredMessagesEmpty();
        return new TSponsoredMessages
        {
            PostsBetween = Math.Clamp(options.Value.SponsoredPostsBetween, 1, 50),
            Messages = [.. messages],
            Chats = [],
            Users = []
        };
    }
}
