namespace MyTelegram.MTProto;

/// <summary>
/// Per-connection MTProto transport state.
/// Receive-side members are only used by the connection's receive loop. <see cref="OutboundSeqNo"/> is
/// changed while a frame is encoded, so encoding must be serialized per connection (together with the
/// obfuscation counter <see cref="IClientData.ReceiveCount"/>).
/// </summary>
public sealed class MtpTransportState
{
    public bool HasPendingHeader { get; private set; }
    public int PendingHeaderLength { get; private set; }
    public int PendingBodyLength { get; private set; }
    public bool PendingQuickAckRequested { get; private set; }
    public int PendingFullLengthField { get; private set; }
    public int PendingFullSeqNo { get; private set; }
    public int InboundSeqNo { get; set; }
    public int OutboundSeqNo { get; set; }
    public MtpQuickAckTracker QuickAck { get; } = new();

    internal void SetPendingHeader(int headerLength,
        int bodyLength,
        bool quickAckRequested,
        int fullLengthField,
        int fullSeqNo)
    {
        HasPendingHeader = true;
        PendingHeaderLength = headerLength;
        PendingBodyLength = bodyLength;
        PendingQuickAckRequested = quickAckRequested;
        PendingFullLengthField = fullLengthField;
        PendingFullSeqNo = fullSeqNo;
    }

    internal void ClearPendingHeader()
    {
        HasPendingHeader = false;
        PendingHeaderLength = 0;
        PendingBodyLength = 0;
        PendingQuickAckRequested = false;
        PendingFullLengthField = 0;
        PendingFullSeqNo = 0;
    }
}

public enum QuickAckAcceptResult
{
    Accepted,
    Invalid,
    Duplicate,
    NotRequested
}

public sealed class MtpQuickAckTracker
{
    public const int MaxPendingRequests = 4096;
    public const uint TokenFlag = 0x80000000;

    private const int RecentTokenCapacity = 64;
    private readonly Lock _lock = new();
    private readonly uint[] _recentTokens = new uint[RecentTokenCapacity];
    private int _recentTokenCount;
    private int _recentTokenIndex;
    private int _pendingCount;

    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _pendingCount;
            }
        }
    }

    public bool OnRequested()
    {
        lock (_lock)
        {
            if (_pendingCount >= MaxPendingRequests)
            {
                return false;
            }

            _pendingCount++;
            return true;
        }
    }

    public QuickAckAcceptResult TryAccept(uint token)
    {
        if ((token & TokenFlag) == 0)
        {
            return QuickAckAcceptResult.Invalid;
        }

        lock (_lock)
        {
            for (var i = 0; i < _recentTokenCount; i++)
            {
                if (_recentTokens[i] == token)
                {
                    return QuickAckAcceptResult.Duplicate;
                }
            }

            if (_pendingCount == 0)
            {
                return QuickAckAcceptResult.NotRequested;
            }

            _pendingCount--;
            _recentTokens[_recentTokenIndex] = token;
            _recentTokenIndex = (_recentTokenIndex + 1) % RecentTokenCapacity;
            if (_recentTokenCount < RecentTokenCapacity)
            {
                _recentTokenCount++;
            }

            return QuickAckAcceptResult.Accepted;
        }
    }

    public int Reset()
    {
        lock (_lock)
        {
            var count = _pendingCount;
            _pendingCount = 0;
            return count;
        }
    }
}
