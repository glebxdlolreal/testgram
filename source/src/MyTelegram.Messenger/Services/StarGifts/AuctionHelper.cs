using MongoDB.Driver;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// TL shapes of a gift auction. See https://corefork.telegram.org/api/auctions
/// </summary>
public static class AuctionHelper
{
    /// <summary>Active bids, best first: higher amount wins, an earlier bid wins a tie.</summary>
    public static IEnumerable<AuctionBid> Ranked(AuctionDocument doc) => (doc.Bids ?? [])
        .Where(b => !b.Returned)
        .OrderByDescending(b => b.Amount)
        .ThenBy(b => b.Date);

    public static int TotalGifts(AuctionDocument doc) =>
        doc.AvailabilityTotal ?? Math.Max(0, doc.GiftsPerRound) * Math.Max(1, doc.TotalRounds);

    public static int Distributed(AuctionDocument doc) => Math.Max(0, TotalGifts(doc) - doc.GiftsLeft);

    /// <summary>
    /// Positions reported in <c>bid_levels</c>: exact up to 100, then 200..900, 1000..9000 and so on,
    /// up to <c>gifts_left</c>.
    /// </summary>
    public static IEnumerable<int> LevelPositions(int count)
    {
        for (var pos = 1; pos <= count; )
        {
            yield return pos;
            pos += pos < 100 ? 1 : (int)Math.Pow(10, Math.Floor(Math.Log10(pos)));
        }
    }

    public static IStarGiftAuctionState ToState(AuctionDocument doc)
    {
        if (doc.Finished)
        {
            return new TStarGiftAuctionStateFinished
            {
                StartDate = doc.StartDate,
                EndDate = doc.EndDate,
                AveragePrice = doc.AveragePrice,
            };
        }

        var ranked = Ranked(doc).ToList();
        var levelCount = Math.Min(ranked.Count, Math.Max(doc.GiftsLeft, 0));
        var levels = LevelPositions(levelCount)
            .Where(pos => pos > 0 && pos <= ranked.Count)
            .Select(pos => (IAuctionBidLevel)new TAuctionBidLevel
            {
                Pos = pos,
                Amount = ranked[pos - 1].Amount,
                Date = ranked[pos - 1].Date,
            })
            .ToList();

        var rounds = new List<IStarGiftAuctionRound>();
        foreach (var config in (doc.RoundConfigs ?? []).OrderBy(c => c.RoundNumber))
        {
            rounds.Add(config.ExtendTopCount > 0
                ? new TStarGiftAuctionRoundExtendable
                {
                    Num = config.RoundNumber, Duration = config.DurationSeconds,
                    ExtendTop = config.ExtendTopCount, ExtendWindow = config.ExtendWindowSeconds,
                }
                : new TStarGiftAuctionRound { Num = config.RoundNumber, Duration = config.DurationSeconds });
        }

        if (rounds.Count == 0)
        {
            rounds.Add(doc.RoundExtendTopCount > 0 && doc.RoundExtendWindowSeconds > 0
                ? new TStarGiftAuctionRoundExtendable
                {
                    Num = 1, Duration = doc.RoundDurationSeconds,
                    ExtendTop = doc.RoundExtendTopCount, ExtendWindow = doc.RoundExtendWindowSeconds,
                }
                : new TStarGiftAuctionRound { Num = 1, Duration = doc.RoundDurationSeconds });
        }

        return new TStarGiftAuctionState
        {
            Version = Math.Max(1, doc.Version),
            StartDate = doc.StartDate,
            EndDate = doc.EndDate,
            MinBidAmount = doc.MinBidAmount,
            BidLevels = new TVector<IAuctionBidLevel>(levels),
            TopBidders = new TVector<long>(ranked.Take(3).Select(b => b.UserId)),
            NextRoundAt = doc.NextRoundAt,
            LastGiftNum = Distributed(doc),
            GiftsLeft = Math.Max(0, doc.GiftsLeft),
            CurrentRound = Math.Max(1, Math.Min(doc.CurrentRound, Math.Max(1, doc.TotalRounds))),
            TotalRounds = Math.Max(1, doc.TotalRounds),
            Rounds = new TVector<IStarGiftAuctionRound>(rounds),
        };
    }

    /// <summary>
    /// The caller's state. The bid fields describe the active bid, or the last one when it was
    /// returned (then with <c>returned</c> set); a won bid leaves only <c>acquired_count</c>.
    /// </summary>
    public static TStarGiftAuctionUserState ToUserState(AuctionDocument doc, long userId, int acquiredCount = 0)
    {
        var bids = (doc.Bids ?? []).Where(b => b.UserId == userId).ToList();
        var active = bids.Where(b => !b.Returned).OrderByDescending(b => b.Amount).FirstOrDefault();
        var returned = active == null ? bids.Where(b => b.Outbid && !b.WonGift).OrderByDescending(b => b.Date).FirstOrDefault() : null;
        var bid = active ?? returned;
        if (bid == null)
        {
            return new TStarGiftAuctionUserState { AcquiredCount = acquiredCount };
        }

        IPeer peer = bid.PeerChannelId is > 0
            ? new TPeerChannel { ChannelId = bid.PeerChannelId.Value }
            : new TPeerUser { UserId = bid.PeerUserId ?? userId };

        return new TStarGiftAuctionUserState
        {
            Returned = active == null,
            BidAmount = bid.Amount,
            BidDate = bid.Date,
            MinBidAmount = active != null ? Math.Max(doc.MinBidAmount, bid.Amount + 1) : doc.MinBidAmount,
            BidPeer = peer,
            AcquiredCount = acquiredCount,
        };
    }

    public static async Task<AuctionDocument?> FindAsync(IMongoDatabase db, IInputStarGiftAuction input)
    {
        var col = db.GetCollection<AuctionDocument>(StarGiftAuctionService.AuctionsCollection);
        return input switch
        {
            TInputStarGiftAuction a => await col.Find(x => x.GiftId == a.GiftId).SortByDescending(x => x.StartDate).FirstOrDefaultAsync(),
            TInputStarGiftAuctionSlug s => await col.Find(x => x.Slug == s.Slug).SortByDescending(x => x.StartDate).FirstOrDefaultAsync(),
            _ => null
        };
    }
}
