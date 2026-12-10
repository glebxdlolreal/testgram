namespace MyTelegram.Messenger.Services.Caching;

public class PtsCacheItem(long ownerPeerId, int pts = 1, int qts = 0, int date = 0, int seq = 1, int unreadCount = 0)
{
    private int _unreadCount = unreadCount;
    private int _pts = pts;
    private int _qts = qts;
    private int _date = date;
    private int _seq = seq < 1 ? 1 : seq;

    public long OwnerPeerId { get; } = ownerPeerId;
    public int Date => Volatile.Read(ref _date);
    public int Pts => Volatile.Read(ref _pts);
    public int Qts => Volatile.Read(ref _qts);

    /// <summary>
    /// The <c>seq</c> last written to the read model. Clients refuse to apply a state whose seq
    /// went backwards, so this must stay at 1 or above even for a box that has no stored value yet.
    /// </summary>
    public int Seq => Volatile.Read(ref _seq);
    public int UnreadCount => Volatile.Read(ref _unreadCount);

    public bool TryAdvancePts(int newPts)
    {
        while (true)
        {
            var current = Volatile.Read(ref _pts);
            if (newPts <= current)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _pts, newPts, current) == current)
            {
                Interlocked.Increment(ref _seq);
                Volatile.Write(ref _date, DateTime.UtcNow.ToTimestamp());
                return true;
            }
        }
    }

    public bool TryAdvanceQts(int newQts)
    {
        while (true)
        {
            var current = Volatile.Read(ref _qts);
            if (newQts <= current)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _qts, newQts, current) == current)
            {
                Interlocked.Increment(ref _seq);
                Volatile.Write(ref _date, DateTime.UtcNow.ToTimestamp());
                return true;
            }
        }
    }

    public void IncrementPts()
    {
        Interlocked.Increment(ref _pts);
    }

    public void AddUnreadCount(int unreadCount)
    {
        while (true)
        {
            var current = Volatile.Read(ref _unreadCount);
            var next = Math.Max(0, current + unreadCount);
            if (Interlocked.CompareExchange(ref _unreadCount, next, current) == current)
            {
                break;
            }
        }
    }

    public void AddPts(int ptsCount)
    {
        Interlocked.Add(ref _pts, ptsCount);
    }

    public void AddQts(int qtsCount)
    {
        Interlocked.Add(ref _qts, qtsCount);
    }

    public void IncrementQts()
    {
        Interlocked.Increment(ref _qts);
    }
}