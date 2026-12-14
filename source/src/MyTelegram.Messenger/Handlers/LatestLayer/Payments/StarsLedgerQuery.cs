using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

internal enum StarsWalletKind
{
    /// <summary>The caller's own wallet (<c>inputPeerSelf</c> or the caller's own user id).</summary>
    Self,

    /// <summary>A bot owned by the caller; its Stars live in the same per-user ledger as a user's.</summary>
    Bot,

    /// <summary>A channel the caller administers; its revenue lives in the channel revenue ledger.</summary>
    Channel
}

/// <param name="PeerId">Owner of the ledger: the user/bot id or the channel id.</param>
/// <param name="Ton">Nanogram ledger instead of the Stars one.</param>
internal sealed record StarsWallet(StarsWalletKind Kind, long PeerId, bool Ton)
{
    public string ChannelCurrency => Ton ? ChannelRevenueHelper.TonCurrency : ChannelRevenueHelper.StarsCurrency;
}

internal sealed record StarsLedgerFilter
{
    public bool Inbound { get; init; }
    public bool Outbound { get; init; }
    public bool Ascending { get; init; }
    public string? SubscriptionId { get; init; }
    public string? Offset { get; init; }
    public int Limit { get; init; } = StarsLedgerQuery.DefaultLimit;

    /// <summary><c>inputStarsTransaction</c> pairs for <c>payments.getStarsTransactionsByID</c>.</summary>
    public IReadOnlyList<(string Id, bool Refund)>? Ids { get; init; }
}

/// <summary>
/// Single reader for every Stars/nanogram ledger behind <c>payments.getStarsStatus</c>,
/// <c>payments.getStarsTransactions</c> and <c>payments.getStarsTransactionsByID</c>, so the three
/// methods agree on which wallet a peer names, who may read it, and how it pages.
/// See https://corefork.telegram.org/api/stars#balance-and-transaction-history
/// </summary>
internal static partial class StarsLedgerQuery
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;

    /// <summary>How many recent rows <c>payments.getStarsStatus</c> carries ("the last 5 star transactions").</summary>
    public const int StatusHistoryLimit = 5;

    private const string StarsTransactions = "star-transactions";

    /// <summary>
    /// Resolves <paramref name="peer"/> to a wallet the caller may read: their own, a bot they own,
    /// or a channel they created or administer (the same gate that sets <c>can_view_stars_revenue</c>).
    /// </summary>
    public static async Task<StarsWallet> ResolveWalletAsync(IRequestInput input, IInputPeer? peer, bool ton,
        IPeerHelper peerHelper, IQueryProcessor queryProcessor, IMongoDatabase db,
        bool rejectMegagroupForTon = false, bool useChannelInvalidError = false)
    {
        if (peer is TInputPeerSelf)
        {
            return new StarsWallet(StarsWalletKind.Self, input.UserId, ton);
        }

        if (peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var resolved = peerHelper.GetPeer(peer!, input.UserId);
        switch (resolved.PeerType)
        {
            case PeerType.Self:
            case PeerType.User when resolved.PeerId == input.UserId:
                return new StarsWallet(StarsWalletKind.Self, input.UserId, ton);

            case PeerType.User:
                var bot = await queryProcessor.ProcessAsync(new GetUserByIdQuery(resolved.PeerId));
                if (bot?.Bot != true || bot.IsDeleted == true || !await IsBotOwnerAsync(db, resolved.PeerId, input.UserId))
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                return new StarsWallet(StarsWalletKind.Bot, resolved.PeerId, ton);

            case PeerType.Channel:
                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(resolved.PeerId));
                if (channel == null || channel.IsDeleted || channel.IsMonoforum)
                {
                    if (useChannelInvalidError)
                    {
                        RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                    }
                    else
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }

                if (rejectMegagroupForTon && ton && !channel!.Broadcast)
                {
                    if (useChannelInvalidError)
                    {
                        RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                    }
                    else
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }

                if (!IsChannelAdmin(channel!, input.UserId))
                {
                    RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
                }

                return new StarsWallet(StarsWalletKind.Channel, resolved.PeerId, ton);

            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
        }
    }

    public static bool IsChannelAdmin(IChannelReadModel channel, long userId) =>
        channel.CreatorId == userId || channel.AdminList.Any(a => a.UserId == userId);

    public static Task<bool> IsBotOwnerAsync(IMongoDatabase db, long botUserId, long ownerUserId) =>
        db.GetCollection<BsonDocument>("bot-owners")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.Eq("OwnerId", ownerUserId))
            .Limit(1)
            .AnyAsync();

    public static async Task<IStarsAmount> GetBalanceAsync(IMongoDatabase db, StarsWallet wallet)
    {
        if (wallet.Kind == StarsWalletKind.Channel)
        {
            var (current, currentNanos, _, _) =
                await ChannelRevenueHelper.GetBalanceWithNanosAsync(db, wallet.PeerId, wallet.ChannelCurrency);
            return ChannelRevenueHelper.BuildAmount(wallet.ChannelCurrency, current, currentNanos);
        }

        return wallet.Ton
            ? new TStarsTonAmount { Amount = await TonBalanceHelper.GetBalanceAsync(db, wallet.PeerId) }
            : new TStarsAmount { Amount = await StarsBalanceHelper.GetBalanceAsync(db, wallet.PeerId) };
    }

    public static async Task<TStarsStatus> GetStatusAsync(IMongoDatabase db, IRequestInput input, StarsWallet wallet,
        StarsLedgerFilter filter, IUserConverterService userConverterService, IChatConverterService chatConverterService)
    {
        var (docs, nextOffset) = await LoadAsync(db, wallet, filter);
        var history = await ToTlAsync(db, wallet, docs);
        var (chats, users) = await StarsTransactionPeerHelper.ResolveAsync(input, history, userConverterService, chatConverterService);

        return new TStarsStatus
        {
            Balance = await GetBalanceAsync(db, wallet),
            History = new TVector<IStarsTransaction>(history),
            NextOffset = nextOffset,
            Chats = chats,
            Users = users
        };
    }

    public static async Task<(List<BsonDocument> Docs, string? NextOffset)> LoadAsync(IMongoDatabase db,
        StarsWallet wallet, StarsLedgerFilter filter)
    {
        var b = Builders<BsonDocument>.Filter;
        var (collectionName, query) = wallet switch
        {
            { Kind: StarsWalletKind.Channel } => (ChannelRevenueHelper.TransactionCollection,
                b.Eq("PeerId", wallet.PeerId) & b.Eq("Currency", wallet.ChannelCurrency)),
            { Ton: true } => (TonBalanceHelper.TransactionCollection, b.Eq("UserId", wallet.PeerId)),
            _ => (StarsTransactions, b.Eq("UserId", wallet.PeerId))
        };
        var collection = db.GetCollection<BsonDocument>(collectionName);

        if (filter.Ids != null)
        {
            var ids = filter.Ids.Select(x => x.Id).Distinct().ToList();
            if (ids.Count == 0)
            {
                return ([], null);
            }

            var candidates = await collection.Find(query & b.In("TransactionId", ids)).ToListAsync();
            var matched = filter.Ids
                .Select(requested => candidates.FirstOrDefault(d =>
                    d.GetValue("TransactionId", BsonNull.Value) is BsonString transactionId &&
                    transactionId.Value == requested.Id &&
                    IsRefund(d) == requested.Refund))
                .Where(d => d != null)
                .Select(d => d!)
                .Distinct()
                .ToList();
            return (matched, null);
        }

        if (filter.Inbound && !filter.Outbound)
        {
            query &= b.Gt("Amount", 0L);
        }
        else if (filter.Outbound && !filter.Inbound)
        {
            query &= b.Lt("Amount", 0L);
        }

        if (!string.IsNullOrEmpty(filter.SubscriptionId))
        {
            query &= b.Eq("SubscriptionId", filter.SubscriptionId);
        }

        if (TryParseOffset(filter.Offset, out var offsetDate, out var offsetId))
        {
            query &= filter.Ascending
                ? b.Gt("Date", offsetDate) | (b.Eq("Date", offsetDate) & b.Gt("_id", offsetId))
                : b.Lt("Date", offsetDate) | (b.Eq("Date", offsetDate) & b.Lt("_id", offsetId));
        }

        var sort = filter.Ascending
            ? Builders<BsonDocument>.Sort.Ascending("Date").Ascending("_id")
            : Builders<BsonDocument>.Sort.Descending("Date").Descending("_id");

        var limit = Math.Clamp(filter.Limit <= 0 ? DefaultLimit : filter.Limit, 1, MaxLimit);
        // One extra row tells whether another page exists, so the last page carries no next_offset.
        var docs = await collection.Find(query).Sort(sort).Limit(limit + 1).ToListAsync();
        string? nextOffset = null;
        if (docs.Count > limit)
        {
            docs.RemoveAt(docs.Count - 1);
            nextOffset = FormatOffset(docs[^1]);
        }

        return (docs, nextOffset);
    }

    private static async Task<List<IStarsTransaction>> ToTlAsync(IMongoDatabase db, StarsWallet wallet, List<BsonDocument> docs)
    {
        List<TStarsTransaction> transactions;
        if (wallet.Kind == StarsWalletKind.Channel)
        {
            transactions = docs.Select(d => ChannelRevenueHelper.ToTl(
                BsonSerializer.Deserialize<ChannelRevenueTransactionDocument>(WithStringId(d)))).ToList();
        }
        else if (wallet.Ton)
        {
            transactions = docs.Select(d => TonBalanceHelper.BsonToTl(WithStringId(d))).ToList();
        }
        else
        {
            transactions = docs.Select(d => StarsBalanceHelper.BsonToTl(WithStringId(d))).ToList();
        }

        var slugs = docs.Select(d => d.Contains("StargiftSlug") && d["StargiftSlug"].IsString ? d["StargiftSlug"].AsString : null).ToList();
        await StarsBalanceHelper.HydrateGiftsAsync(db, transactions, slugs);
        return transactions.Cast<IStarsTransaction>().ToList();
    }

    private static bool IsRefund(BsonDocument doc) => doc.Contains("Refund") && doc["Refund"].IsBoolean && doc["Refund"].AsBoolean;

    /// <summary>Older rows may carry an ObjectId <c>_id</c>; the typed documents expect a string.</summary>
    private static BsonDocument WithStringId(BsonDocument doc)
    {
        if (doc.Contains("_id") && !doc["_id"].IsString)
        {
            doc = doc.DeepClone().AsBsonDocument;
            doc["_id"] = doc["_id"].ToString();
        }

        return doc;
    }

    /// <summary>
    /// Offsets encode the (date, _id) position of the last returned row. Ids alone are random GUIDs, so
    /// paging by id against a date-sorted list skipped and repeated rows. ObjectId ids keep their type
    /// so the comparison stays within the same BSON type.
    /// </summary>
    private static string FormatOffset(BsonDocument doc)
    {
        var date = doc.Contains("Date") ? doc["Date"].ToInt64() : 0;
        var id = doc["_id"];
        return id.IsObjectId ? $"{date}:o{id.AsObjectId}" : $"{date}:s{id}";
    }

    private static bool TryParseOffset(string? offset, out long date, out BsonValue id)
    {
        date = 0;
        id = BsonNull.Value;
        if (string.IsNullOrEmpty(offset))
        {
            return false;
        }

        var separator = offset.IndexOf(':');
        if (separator <= 0 || separator + 2 > offset.Length || !long.TryParse(offset[..separator], out date))
        {
            return false;
        }

        var raw = offset[(separator + 2)..];
        switch (offset[separator + 1])
        {
            case 'o' when ObjectId.TryParse(raw, out var objectId):
                id = objectId;
                return true;
            case 's':
                id = raw;
                return true;
            default:
                return false;
        }
    }
}
