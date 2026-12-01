using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Obtain a list of active, expired or cancelled <a href="https://corefork.telegram.org/api/invites#paid-invite-links">Telegram Star subscriptions »</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsSubscriptions"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetStarsSubscriptionsHandler(
    IMongoDatabase mongoDatabase,
    IStarsSubscriptionService starsSubscriptionService,
    IQueryProcessor queryProcessor,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService) : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsSubscriptions, MyTelegram.Schema.Payments.IStarsStatus>
{
    /// <summary>Page size: the method takes no limit, so the server picks one.</summary>
    public const int PageSize = StarsLedgerQuery.DefaultLimit;

    protected override async Task<MyTelegram.Schema.Payments.IStarsStatus> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsSubscriptions obj)
    {
        // "peer: Always pass inputPeerSelf."
        if (obj.Peer is not TInputPeerSelf)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var balance = await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, input.UserId);
        var now = CurrentDate;
        var shortfall = StarsSubscriptionService.GetShortfall(
            await starsSubscriptionService.GetSubscriptionsAsync(input.UserId), balance, now);

        // missing_balance: "only subscriptions expired due to an excessively low Telegram Star balance",
        // i.e. the ones the current balance cannot renew.
        var (documents, nextOffset) = await starsSubscriptionService.GetPageAsync(input.UserId, obj.Offset, PageSize,
            obj.MissingBalance ? p => shortfall.Ids.Contains(p.Id) : null);

        var channelIds = documents.Where(p => !p.Bot).Select(p => p.PeerId).Distinct().ToList();
        var botIds = documents.Where(p => p.Bot).Select(p => p.PeerId).Distinct().ToList();

        // One query for every channel membership on the page: can_refulfill means the user left the
        // channel while the paid period still runs.
        var memberships = channelIds.Count == 0
            ? []
            : await queryProcessor.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(input.UserId, channelIds));
        var joined = memberships.Where(p => p is { Left: false, Kicked: false }).Select(p => p.ChannelId).ToHashSet();

        var subscriptions = documents.Select(document => (IStarsSubscription)new TStarsSubscription
        {
            Id = document.Id,
            Peer = document.Bot
                ? new TPeerUser { UserId = document.PeerId }
                : document.PeerId.ToChannelPeer().ToPeer(),
            UntilDate = document.UntilDate,
            Pricing = new TStarsSubscriptionPricing { Period = document.Period, Amount = document.Amount },
            ChatInviteHash = document.Bot || string.IsNullOrEmpty(document.InviteHash) ? null : document.InviteHash,
            Title = document.Bot ? document.Title : null,
            Photo = document.Bot ? ReadPhoto(document.Photo) : null,
            InvoiceSlug = document.Bot ? document.InvoiceSlug : null,
            Canceled = document.Canceled,
            BotCanceled = document.BotCanceled,
            CanRefulfill = !document.Bot && document.UntilDate > now && !joined.Contains(document.PeerId),
            MissingBalance = shortfall.Ids.Contains(document.Id)
        }).ToList();

        var chats = channelIds.Count == 0
            ? []
            : await chatConverterService.GetChannelListAsync(input, channelIds, memberships, input.Layer);
        var users = botIds.Count == 0
            ? []
            : await userConverterService.GetUserListAsync(input, botIds, layer: input.Layer);

        return new TStarsStatus
        {
            Balance = new TStarsAmount { Amount = balance },
            Subscriptions = [.. subscriptions],
            SubscriptionsNextOffset = nextOffset,
            SubscriptionsMissingBalance = shortfall.MissingAmount > 0 ? shortfall.MissingAmount : null,
            Chats = [.. chats],
            Users = [.. users]
        };
    }

    private static IWebDocument? ReadPhoto(byte[]? photo)
    {
        if (photo is not { Length: > 0 })
        {
            return null;
        }

        var memory = new ReadOnlyMemory<byte>(photo);
        return memory.Read<IWebDocument>();
    }
}
