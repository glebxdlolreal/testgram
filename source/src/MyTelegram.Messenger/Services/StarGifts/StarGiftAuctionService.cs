using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IStarGiftAuctionService
{
    Task<MyTelegram.Schema.Payments.IStarGiftAuctionState> GetStateAsync(IRequestInput input, IInputStarGiftAuction auction, int version);
    Task<IStarGiftActiveAuctions> GetActiveAsync(IRequestInput input, long hash);
    Task<IStarGiftAuctionAcquiredGifts> GetAcquiredAsync(IRequestInput input, long giftId);

    /// <summary>Stars that placing the bid moves: the whole bid, or the raise over the existing one.</summary>
    Task<long> BidPriceAsync(IRequestInput input, TInputInvoiceStarGiftAuctionBid bid);
    Task<IPaymentResult> PlaceBidAsync(IRequestInput input, TInputInvoiceStarGiftAuctionBid bid);

    /// <summary>Closes due rounds, delivers won gifts and refunds bids that can no longer win.</summary>
    Task ProcessDueRoundsAsync();
}

/// <summary>
/// Collectible gift auctions. See https://corefork.telegram.org/api/auctions
/// </summary>
public sealed class StarGiftAuctionService(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IMessageAppService messageAppService,
    IObjectMessageSender objectMessageSender,
    IUserConverterService userConverterService,
    ILogger<StarGiftAuctionService> logger,
    IChatConverterService chatConverterService,
    IAppConfigHelper? appConfigHelper = null) : IStarGiftAuctionService, ITransientDependency
{
    public const string AuctionsCollection = "star-gift-auctions";
    public const string AcquiredCollection = "star-gift-auction-acquired";
    private const string SubscribersCollection = "star-gift-auction-subscribers";

    private IMongoCollection<AuctionDocument> Auctions => mongoDatabase.GetCollection<AuctionDocument>(AuctionsCollection);
    private IMongoCollection<AuctionAcquiredGiftDocument> Acquired => mongoDatabase.GetCollection<AuctionAcquiredGiftDocument>(AcquiredCollection);
    private IMongoCollection<BsonDocument> Subscribers => mongoDatabase.GetCollection<BsonDocument>(SubscribersCollection);

    private static int Now => DateTime.UtcNow.ToTimestamp();

    // ------------------------------------------------------------------ reading

    public async Task<MyTelegram.Schema.Payments.IStarGiftAuctionState> GetStateAsync(IRequestInput input, IInputStarGiftAuction auctionInput, int version)
    {
        var auction = await AuctionHelper.FindAsync(mongoDatabase, auctionInput);
        if (auction == null)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        // Every call renews the subscription to updateStarGiftAuctionState, NotModified included.
        var subscriptionId = $"{auction!.GiftId}-{input.UserId}";
        await Subscribers.ReplaceOneAsync(Builders<BsonDocument>.Filter.Eq("_id", subscriptionId), new BsonDocument
        {
            ["_id"] = subscriptionId,
            ["gift_id"] = auction.GiftId,
            ["user_id"] = input.UserId,
            ["expires_at"] = Now + StarGiftLimits.AuctionSubscriptionSeconds
        }, new ReplaceOptions { IsUpsert = true });

        var gifts = await AuctionGiftsAsync([auction]);
        var acquired = (int)await Acquired.CountDocumentsAsync(x => x.GiftId == auction.GiftId && x.UserId == input.UserId);
        MyTelegram.Schema.IStarGiftAuctionState state = !auction.Finished && version != 0 && version == auction.Version
            ? new TStarGiftAuctionStateNotModified()
            : AuctionHelper.ToState(auction);

        var topIds = AuctionHelper.Ranked(auction).Take(3).Select(b => b.UserId).Where(id => id > 0).ToList();
        var users = topIds.Count > 0 ? await userConverterService.GetUserListAsync(input, topIds) : [];

        return new MyTelegram.Schema.Payments.TStarGiftAuctionState
        {
            Gift = gifts[auction.GiftId],
            State = state,
            UserState = AuctionHelper.ToUserState(auction, input.UserId, acquired),
            Timeout = auction.Finished ? 0 : StarGiftLimits.AuctionSubscriptionSeconds,
            Users = new TVector<IUser>(users.Cast<IUser>()),
            Chats = new TVector<IChat>(),
        };
    }

    public async Task<IStarGiftActiveAuctions> GetActiveAsync(IRequestInput input, long hash)
    {
        var auctions = await Auctions.Find(Builders<AuctionDocument>.Filter.Eq(a => a.Finished, false) &
                                           Builders<AuctionDocument>.Filter.ElemMatch(a => a.Bids, b => b.UserId == input.UserId))
            .SortBy(a => a.StartDate).ToListAsync();

        var gifts = await AuctionGiftsAsync(auctions);
        var states = new List<IStarGiftActiveAuctionState>();
        var hashNumbers = new List<long>();
        foreach (var auction in auctions)
        {
            var acquired = (int)await Acquired.CountDocumentsAsync(x => x.GiftId == auction.GiftId && x.UserId == input.UserId);
            var userState = AuctionHelper.ToUserState(auction, input.UserId, acquired);
            if (userState.BidDate.HasValue)
            {
                hashNumbers.Add(auction.Version);
                hashNumbers.Add(userState.BidDate.Value);
            }

            states.Add(new TStarGiftActiveAuctionState
            {
                Gift = gifts[auction.GiftId],
                State = AuctionHelper.ToState(auction),
                UserState = userState,
            });
        }

        // The client hashes version + bid_date of the auctions it caches, in order.
        var current = hashNumbers.Count == 0 ? 0 : VectorHashHelper.ComputeHash(hashNumbers);
        if (hash != 0 && hash == current)
        {
            return new TStarGiftActiveAuctionsNotModified();
        }

        return new TStarGiftActiveAuctions
        {
            Auctions = new TVector<IStarGiftActiveAuctionState>(states),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
        };
    }

    public async Task<IStarGiftAuctionAcquiredGifts> GetAcquiredAsync(IRequestInput input, long giftId)
    {
        var docs = await Acquired.Find(x => x.GiftId == giftId && x.UserId == input.UserId).SortBy(x => x.Round).ThenBy(x => x.Pos).ToListAsync();
        var userIds = docs.Where(d => d.PeerChannelId == 0).Select(d => d.PeerUserId > 0 ? d.PeerUserId : d.UserId).Distinct().ToList();
        var users = userIds.Count > 0 ? await userConverterService.GetUserListAsync(input, userIds) : [];
        var channelIds = docs.Where(d => d.PeerChannelId > 0).Select(d => d.PeerChannelId).Distinct().ToList();
        var chats = channelIds.Count > 0 ? await chatConverterService.GetChannelListAsync(input, channelIds) : [];
        return new TStarGiftAuctionAcquiredGifts
        {
            Gifts = new TVector<IStarGiftAuctionAcquiredGift>(docs.Select(d => (IStarGiftAuctionAcquiredGift)new TStarGiftAuctionAcquiredGift
            {
                Peer = d.PeerChannelId > 0
                    ? new TPeerChannel { ChannelId = d.PeerChannelId }
                    : new TPeerUser { UserId = d.PeerUserId > 0 ? d.PeerUserId : d.UserId },
                Date = d.Date,
                BidAmount = d.BidAmount,
                Round = d.Round,
                Pos = d.Pos,
                NameHidden = d.NameHidden,
                Message = d.MessageText != null ? new TTextWithEntities { Text = d.MessageText, Entities = d.MessageEntities ?? [] } : null,
                GiftNum = d.GiftNum,
            })),
            Users = new TVector<IUser>(users.Cast<IUser>()),
            Chats = new TVector<IChat>(chats),
        };
    }

    // ------------------------------------------------------------------ bidding

    private async Task<(AuctionDocument Auction, AuctionBid? Existing, Peer? Recipient)> ValidateBidAsync(IRequestInput input, TInputInvoiceStarGiftAuctionBid bid)
    {
        var auction = await Auctions.Find(x => x.GiftId == bid.GiftId && !x.Finished).FirstOrDefaultAsync();
        if (auction == null || auction.StartDate > Now)
        {
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        var existing = auction!.Bids.FirstOrDefault(b => b.UserId == input.UserId && !b.Returned);
        Peer? recipient = null;
        if (existing != null)
        {
            // Raising a bid: the recipient, message and hide_name of a bid cannot change.
            if (!bid.UpdateBid || bid.Peer != null || bid.Message != null || bid.HideName)
            {
                RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
            }

            if (bid.BidAmount <= existing.Amount)
            {
                StarGiftErrors.Throw("STARGIFT_BID_TOO_LOW");
            }
        }
        else
        {
            if (bid.UpdateBid || bid.Peer == null)
            {
                RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
            }

            recipient = peerHelper.GetPeer(bid.Peer!, input.UserId);
            if (recipient.PeerType == PeerType.Self) recipient = new Peer(PeerType.User, input.UserId);
            if (recipient.PeerType == PeerType.Channel)
            {
                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(recipient.PeerId));
                if (channel is not { Broadcast: true }) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
            else if (recipient.PeerType != PeerType.User || PeerKindHelper.IsSystemUserId(recipient.PeerId))
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (bid.Message is TTextWithEntities { Text: { } bidMsgText } && bidMsgText.Length > StarGiftLimits.GetMessageLengthMax(appConfigHelper))
            {
                RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
            }
        }

        var minimum = AuctionHelper.ToUserState(auction, input.UserId, 0).MinBidAmount ?? auction.MinBidAmount;
        if (bid.BidAmount < Math.Max(auction.MinBidAmount, existing != null ? existing.Amount + 1 : minimum))
        {
            StarGiftErrors.Throw("STARGIFT_BID_TOO_LOW");
        }

        return (auction, existing, recipient);
    }

    public async Task<long> BidPriceAsync(IRequestInput input, TInputInvoiceStarGiftAuctionBid bid)
    {
        var (_, existing, _) = await ValidateBidAsync(input, bid);
        return bid.BidAmount - (existing?.Amount ?? 0);
    }

    public async Task<IPaymentResult> PlaceBidAsync(IRequestInput input, TInputInvoiceStarGiftAuctionBid bid)
    {
        var (auction, existing, recipient) = await ValidateBidAsync(input, bid);
        var delta = bid.BidAmount - (existing?.Amount ?? 0);
        if (!await StarsBalanceHelper.TryDebitAsync(mongoDatabase, input.UserId, delta))
        {
            RpcErrors.RpcErrors400.BalanceTooLow.ThrowRpcError();
        }

        var now = Now;
        var oldTop = AuctionHelper.Ranked(auction).Take(Math.Max(1, ExtendTop(auction))).Select(b => b.UserId).ToList();
        if (existing != null)
        {
            existing.Amount = bid.BidAmount;
            existing.Date = now;
        }
        else
        {
            var text = bid.Message as TTextWithEntities;
            auction.Bids.Add(new AuctionBid
            {
                UserId = input.UserId,
                Amount = bid.BidAmount,
                Date = now,
                NameHidden = bid.HideName,
                MessageText = string.IsNullOrEmpty(text?.Text) ? null : text!.Text,
                MessageEntities = string.IsNullOrEmpty(text?.Text) ? null : text!.Entities,
                PeerUserId = recipient!.PeerType == PeerType.User ? recipient.PeerId : null,
                PeerChannelId = recipient.PeerType == PeerType.Channel ? recipient.PeerId : null,
                RoundNumber = auction.CurrentRound,
            });
        }

        // Extendable rounds: a change among the top positions close to the end prolongs the round.
        var newTop = AuctionHelper.Ranked(auction).Take(Math.Max(1, ExtendTop(auction))).Select(b => b.UserId).ToList();
        var window = ExtendWindow(auction);
        if (window > 0 && auction.NextRoundAt > 0 && auction.NextRoundAt - now < window && !oldTop.SequenceEqual(newTop))
        {
            auction.NextRoundAt = now + window;
        }

        var previousVersion = auction.Version;
        auction.Version++;
        var saved = await Auctions.ReplaceOneAsync(a => a.Id == auction.Id && a.Version == previousVersion, auction);
        if (saved.ModifiedCount == 0)
        {
            // Someone else changed the auction meanwhile: give the stars back and let the client retry.
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, delta);
            RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
        }

        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, -delta, title: await TitleAsync(auction),
            stargiftAuctionBid: true);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);

        var acquired = (int)await Acquired.CountDocumentsAsync(x => x.GiftId == auction.GiftId && x.UserId == input.UserId);
        var userUpdate = new TUpdateStarGiftAuctionUserState { GiftId = auction.GiftId, UserState = AuctionHelper.ToUserState(auction, input.UserId, acquired) };
        await PushUserStatesAsync(auction, oldTop.Concat(newTop).Where(id => id != input.UserId).Distinct());
        await PushStateAsync(auction);

        return new TPaymentResult { Updates = Updates(userUpdate) };
    }

    // ------------------------------------------------------------------ rounds

    public async Task ProcessDueRoundsAsync()
    {
        var now = Now;
        var active = await Auctions.Find(a => !a.Finished && a.StartDate <= now).ToListAsync();
        foreach (var auction in active)
        {
            try
            {
                if (auction.NextRoundAt == 0)
                {
                    // The auction just started: schedule the end of the first round.
                    var previous = auction.Version;
                    auction.CurrentRound = Math.Max(1, auction.CurrentRound);
                    auction.NextRoundAt = auction.StartDate + RoundDuration(auction, auction.CurrentRound);
                    auction.Version++;
                    if ((await Auctions.ReplaceOneAsync(a => a.Id == auction.Id && a.Version == previous, auction)).ModifiedCount > 0)
                    {
                        await PushStateAsync(auction);
                    }

                    continue;
                }

                if (auction.NextRoundAt <= now)
                {
                    await CloseRoundAsync(auction);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error processing auction {GiftId}", auction.GiftId);
            }
        }
    }

    private async Task CloseRoundAsync(AuctionDocument auction)
    {
        var now = Now;
        var previousVersion = auction.Version;
        var winners = AuctionHelper.Ranked(auction).Take(Math.Min(auction.GiftsPerRound, auction.GiftsLeft)).ToList();
        var distributedBefore = AuctionHelper.Distributed(auction);
        var round = auction.CurrentRound;

        for (var i = 0; i < winners.Count; i++)
        {
            winners[i].Returned = true;
            winners[i].WonGift = true;
            winners[i].WonGiftNum = distributedBefore + i + 1;
        }

        auction.GiftsLeft -= winners.Count;
        auction.CurrentRound++;
        auction.Version++;
        var finished = auction.GiftsLeft <= 0 || auction.CurrentRound > auction.TotalRounds;

        // Bids that can no longer win (beyond the remaining supply), and every bid at the end, are refunded.
        var refunds = finished
            ? AuctionHelper.Ranked(auction).ToList()
            : AuctionHelper.Ranked(auction).Skip(Math.Max(0, auction.GiftsLeft)).ToList();
        foreach (var bid in refunds)
        {
            bid.Returned = true;
            bid.Outbid = true;
        }

        if (winners.Count > 0)
        {
            auction.AveragePrice = (auction.AveragePrice * auction.AveragePriceCount + winners.Sum(w => w.Amount)) /
                                   (auction.AveragePriceCount + winners.Count);
            auction.AveragePriceCount += winners.Count;
        }

        if (finished)
        {
            auction.Finished = true;
            auction.NextRoundAt = 0;
            auction.EndDate = now;
        }
        else
        {
            auction.NextRoundAt = now + RoundDuration(auction, auction.CurrentRound);
        }

        // Commit first: the version guard makes a round close exactly once even with several workers.
        if ((await Auctions.ReplaceOneAsync(a => a.Id == auction.Id && a.Version == previousVersion, auction)).ModifiedCount == 0)
        {
            return;
        }

        await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts").UpdateOneAsync(g => g.GiftId == auction.GiftId,
            Builders<StarGiftDocument>.Update.Set(g => g.AvailabilityRemains, Math.Max(0, auction.GiftsLeft))
                .Set(g => g.SoldOut, auction.GiftsLeft <= 0)
                .Set(g => g.LastSaleDate, now));

        var giftDoc = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts").Find(g => g.GiftId == auction.GiftId).FirstOrDefaultAsync();
        for (var i = 0; i < winners.Count; i++)
        {
            await DeliverAsync(auction, giftDoc, winners[i], round, i + 1, (int)winners[i].WonGiftNum!.Value);
        }

        foreach (var bid in refunds)
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, bid.UserId, bid.Amount);
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, bid.UserId, bid.Amount, refund: true, stargiftAuctionBid: true,
                title: giftDoc?.Title ?? "Gift auction");
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, bid.UserId);
        }

        await PushUserStatesAsync(auction, winners.Concat(refunds).Select(b => b.UserId).Distinct());
        await PushStateAsync(auction);

        logger.LogInformation("Auction {GiftId} round {Round} closed: {Winners} winners, {Refunds} refunds, {Left} left, finished={Finished}",
            auction.GiftId, round, winners.Count, refunds.Count, auction.GiftsLeft, auction.Finished);
    }

    /// <summary>Delivers a won gift: stored on the recipient, announced with <c>messageActionStarGift{auction_acquired}</c>.</summary>
    private async Task DeliverAsync(AuctionDocument auction, StarGiftDocument? giftDoc, AuctionBid bid, int round, int pos, int giftNum)
    {
        var recipientUser = bid.PeerChannelId is > 0 ? 0 : bid.PeerUserId ?? bid.UserId;
        var recipientChannel = bid.PeerChannelId ?? 0;
        var now = Now;

        await Acquired.InsertOneAsync(new AuctionAcquiredGiftDocument
        {
            GiftId = auction.GiftId, UserId = bid.UserId, Date = now, BidAmount = bid.Amount, Round = round, Pos = pos,
            GiftNum = giftNum, NameHidden = bid.NameHidden, MessageText = bid.MessageText,
            MessageEntities = bid.MessageEntities, PeerUserId = recipientUser, PeerChannelId = recipientChannel,
        });

        if (giftDoc == null) return;

        var randomId = Random.Shared.NextInt64(1, long.MaxValue);
        var saved = new SavedStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerUserId = recipientUser,
            OwnerChannelId = recipientChannel,
            FromUserId = bid.UserId,
            IsAuction = true,
            GiftNum = giftNum,
            GiftId = giftDoc.GiftId,
            Stars = bid.Amount,
            ConvertStars = 0,
            UpgradeStars = giftDoc.UpgradeStars,
            NameHidden = bid.NameHidden,
            Saved = true,
            Date = now,
            MessageText = bid.MessageText,
            MessageEntities = bid.MessageEntities,
            RandomId = randomId,
            MessageRandomId = randomId,
            PrepaidUpgradeHash = giftDoc.UpgradeStars is > 0 ? Guid.NewGuid().ToString("N") : null,
            DocumentId = giftDoc.DocumentId,
            DocumentAccessHash = giftDoc.DocumentAccessHash,
            FileReference = giftDoc.FileReference,
            DocumentDate = giftDoc.DocumentDate,
            MimeType = giftDoc.MimeType,
            DocumentSize = giftDoc.DocumentSize,
            DcId = giftDoc.DcId,
        };
        await mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts").InsertOneAsync(saved);

        IPeer toId = recipientChannel > 0 ? new TPeerChannel { ChannelId = recipientChannel } : new TPeerUser { UserId = recipientUser };
        TMessageActionStarGift Action(bool fromBidder) => new()
        {
            Gift = StarGiftTlBuilder.FromGift(giftDoc),
            AuctionAcquired = true,
            Saved = true,
            NameHidden = bid.NameHidden,
            CanUpgrade = giftDoc.UpgradeStars is > 0,
            PrepaidUpgradeHash = saved.PrepaidUpgradeHash,
            GiftNum = giftNum,
            ToId = toId,
            FromId = fromBidder ? new TPeerUser { UserId = bid.UserId } : null,
            Message = bid.MessageText == null ? null : new TTextWithEntities { Text = bid.MessageText, Entities = bid.MessageEntities ?? [] },
            Peer = recipientChannel > 0 ? new TPeerChannel { ChannelId = recipientChannel } : null,
            SavedId = recipientChannel > 0 ? saved.RandomId : null,
        };

        // The bidder is told by the service notifications chat; a different recipient gets the gift from the bidder.
        await SendAsync(MyTelegramConsts.NotificationServiceUserId, bid.UserId,
            recipientUser == bid.UserId ? randomId : Random.Shared.NextInt64(1, long.MaxValue), Action(false));
        if (recipientUser > 0 && recipientUser != bid.UserId)
        {
            await SendAsync(bid.UserId, recipientUser, randomId, Action(true));
        }
    }

    // ------------------------------------------------------------------ helpers

    private Task SendAsync(long fromUserId, long toUserId, long randomId, IMessageAction action) =>
        messageAppService.SendMessageAsync([new SendMessageInput(
            RequestInfo.Empty with { UserId = fromUserId, Layer = MyTelegramConsts.Layer, Date = Now, RequestId = Guid.NewGuid() },
            fromUserId,
            new Peer(PeerType.User, toUserId),
            string.Empty,
            randomId,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action)]);

    private async Task PushStateAsync(AuctionDocument auction)
    {
        var now = Now;
        var subscribers = await Subscribers.Find(Builders<BsonDocument>.Filter.Eq("gift_id", auction.GiftId) &
                                                 Builders<BsonDocument>.Filter.Gt("expires_at", now)).ToListAsync();
        var bidders = auction.Bids.Where(b => !b.Returned).Select(b => b.UserId);
        var state = AuctionHelper.ToState(auction);
        foreach (var userId in subscribers.Select(s => s["user_id"].ToInt64()).Concat(bidders).Distinct())
        {
            await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId),
                Updates(new TUpdateStarGiftAuctionState { GiftId = auction.GiftId, State = state }));
        }
    }

    private async Task PushUserStatesAsync(AuctionDocument auction, IEnumerable<long> userIds)
    {
        foreach (var userId in userIds)
        {
            var acquired = (int)await Acquired.CountDocumentsAsync(x => x.GiftId == auction.GiftId && x.UserId == userId);
            await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId),
                Updates(new TUpdateStarGiftAuctionUserState { GiftId = auction.GiftId, UserState = AuctionHelper.ToUserState(auction, userId, acquired) }));
        }
    }

    private async Task<Dictionary<long, TStarGift>> AuctionGiftsAsync(IReadOnlyCollection<AuctionDocument> auctions)
    {
        if (auctions.Count == 0) return [];
        var ids = auctions.Select(a => a.GiftId).ToArray();
        var gifts = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
            .Find(Builders<StarGiftDocument>.Filter.In(g => g.GiftId, ids)).ToListAsync();
        var byId = gifts.ToDictionary(g => g.GiftId);
        var counts = await UpgradeAttributeHelper.VariantCountsAsync(mongoDatabase, gifts);
        var result = new Dictionary<long, TStarGift>();
        foreach (var auction in auctions)
        {
            if (!byId.TryGetValue(auction.GiftId, out var gift))
            {
                RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
            }

            gift!.AvailabilityRemains = Math.Max(0, auction.GiftsLeft);
            result[auction.GiftId] = StarGiftTlBuilder.FromGift(gift,
                new StarGiftTlExtras(UpgradeVariants: counts.GetValueOrDefault(auction.GiftId)));
        }
        return result;
    }

    private async Task<string> TitleAsync(AuctionDocument auction) =>
        (await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts").Find(x => x.GiftId == auction.GiftId).FirstOrDefaultAsync())?.Title ?? "Gift auction";

    private static AuctionRoundConfig? RoundConfig(AuctionDocument auction, int round) =>
        auction.RoundConfigs.Where(c => c.RoundNumber <= round).OrderByDescending(c => c.RoundNumber).FirstOrDefault();

    private static int RoundDuration(AuctionDocument auction, int round) =>
        RoundConfig(auction, round)?.DurationSeconds is > 0 and var d ? d : Math.Max(30, auction.RoundDurationSeconds);

    private static int ExtendTop(AuctionDocument auction) =>
        RoundConfig(auction, auction.CurrentRound)?.ExtendTopCount ?? auction.RoundExtendTopCount;

    private static int ExtendWindow(AuctionDocument auction) =>
        RoundConfig(auction, auction.CurrentRound) is { } c ? (c.ExtendTopCount > 0 ? c.ExtendWindowSeconds : 0) : auction.RoundExtendWindowSeconds;

    private static TUpdates Updates(params IUpdate[] updates) => new()
    {
        Updates = new TVector<IUpdate>(updates), Users = new TVector<IUser>(), Chats = new TVector<IChat>(), Date = Now, Seq = 0
    };
}
