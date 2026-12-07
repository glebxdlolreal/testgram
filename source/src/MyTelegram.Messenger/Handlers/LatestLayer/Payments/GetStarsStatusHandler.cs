using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Get the current <a href="https://corefork.telegram.org/api/stars">Telegram Stars balance</a> of the current account (with peer=<a href="https://corefork.telegram.org/constructor/inputPeerSelf">inputPeerSelf</a>), or the stars balance of the bot or channel specified in <code>peer</code>.
/// The result also carries the last 5 transactions, see <a href="https://corefork.telegram.org/api/stars#balance-and-transaction-history">here »</a>.
/// Possible errors
/// Code Type Description
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarsStatus"/> </c></para>
/// </summary>
internal sealed class GetStarsStatusHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IStarsSubscriptionService? starsSubscriptionService = null,
    IAccessHashHelper2? accessHashHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarsStatus, IStarsStatus>
{
    protected override async Task<IStarsStatus> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarsStatus obj)
    {
        if (accessHashHelper != null && obj.Peer is not (null or TInputPeerEmpty or TInputPeerSelf))
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        }

        // inputPeerSelf and an explicit self user id both mean "my own wallet" — the client sends
        // either form depending on the screen.
        var wallet = await StarsLedgerQuery.ResolveWalletAsync(
            input,
            obj.Peer,
            obj.Ton,
            peerHelper,
            queryProcessor,
            mongoDatabase,
            rejectMegagroupForTon: true);
        var status = await StarsLedgerQuery.GetStatusAsync(mongoDatabase, input, wallet,
            new StarsLedgerFilter { Limit = StarsLedgerQuery.StatusHistoryLimit },
            userConverterService, chatConverterService);

        // For the caller's own Stars wallet (outside a business connection), attach subscriptions
        // and any shortfall so clients opening the Stars screen have complete payments.starsStatus.
        if (wallet.Kind == StarsWalletKind.Self
            && !obj.Ton
            && BusinessConnectionScope.CurrentBotId == null
            && starsSubscriptionService != null)
        {
            await AttachSubscriptionsAsync(input, status);
        }

        return status;
    }

    private async Task AttachSubscriptionsAsync(IRequestInput input, TStarsStatus status)
    {
        var balance = status.Balance is TStarsAmount sa ? sa.Amount : 0L;
        var now = CurrentDate;
        var allSubs = await starsSubscriptionService!.GetSubscriptionsAsync(input.UserId);
        if (allSubs.Count == 0)
        {
            return;
        }

        var shortfall = StarsSubscriptionService.GetShortfall(allSubs, balance, now);
        var (documents, nextOffset) = await starsSubscriptionService.GetPageAsync(
            input.UserId, offset: null, limit: StarsLedgerQuery.StatusHistoryLimit);
        if (documents.Count == 0)
        {
            if (shortfall.MissingAmount > 0)
            {
                status.SubscriptionsMissingBalance = shortfall.MissingAmount;
            }
            return;
        }

        var channelIds = documents.Where(p => !p.Bot).Select(p => p.PeerId).Distinct().ToList();
        var botIds = documents.Where(p => p.Bot).Select(p => p.PeerId).Distinct().ToList();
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

        status.Subscriptions = [.. subscriptions];
        status.SubscriptionsNextOffset = nextOffset;
        status.SubscriptionsMissingBalance = shortfall.MissingAmount > 0 ? shortfall.MissingAmount : null;

        var existingChatIds = status.Chats.Select(c => c.Id).ToHashSet();
        var missingChannelIds = channelIds.Where(id => !existingChatIds.Contains(id)).ToList();
        if (missingChannelIds.Count > 0)
        {
            var subChats = await chatConverterService.GetChannelListAsync(input, missingChannelIds, memberships, input.Layer);
            foreach (var chat in subChats)
            {
                status.Chats.Add(chat);
            }
        }

        var existingUserIds = status.Users.Select(u => u.Id).ToHashSet();
        var missingBotIds = botIds.Where(id => !existingUserIds.Contains(id)).ToList();
        if (missingBotIds.Count > 0)
        {
            var subUsers = await userConverterService.GetUserListAsync(input, missingBotIds, layer: input.Layer);
            foreach (var user in subUsers)
            {
                status.Users.Add(user);
            }
        }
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
