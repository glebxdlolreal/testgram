using MyTelegram.Messenger.Services.Filters;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using IMessageViews = MyTelegram.Schema.IMessageViews;

namespace MyTelegram.Messenger.Services.Impl;

public class ChannelMessageViewsAppService(
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    ILogger<ChannelMessageViewsAppService> logger)
    : IChannelMessageViewsAppService, ISingletonDependency
{
    public const int MaxIncrementMessageCount = 100;
    private const int FilterCount = 3;
    private const int FilterKeyLength = 20;

    // 1M views per day, and the data from the first day will be cleared after 3 days.
    // 1M entries take up more than 2.5 MB of memory.
    private static readonly SimpleCuckooFilter[] Filters = [new(), new(), new()];

    // SimpleCuckooFilter is not thread-safe; every access to the filters must hold this lock.
    private static readonly Lock FilterLock = new();

    private static readonly string ViewsFilterFileName = "views";
    private static readonly string ViewsFilterStateFileName = "views_state";
    private static int _currentIndex;
    private static DateTime _currentFilterDate = DateTime.UtcNow.Date;
    private static bool _filterFullLogged;

    public static void GenerateFilterKey(long selfUserId, long channelId, int messageId, Span<byte> key)
    {
        BinaryPrimitives.WriteInt64LittleEndian(key, selfUserId);
        BinaryPrimitives.WriteInt64LittleEndian(key.Slice(8), channelId);
        BinaryPrimitives.WriteInt32LittleEndian(key.Slice(16), messageId);
    }

    public async Task<IList<IMessageViews>> GetMessageViewsAsync(long selfUserId,
        long authKeyId,
        long channelId,
        List<int> messageIdList,
        bool increment)
    {
        var validMessageIdList = messageIdList.Where(p => p > 0).Distinct().ToList();
        var messageViews = validMessageIdList.Count == 0
            ? new Dictionary<int, MessageView>()
            : (await queryProcessor
                .ProcessAsync(new GetMessageViewsQuery(channelId, validMessageIdList))
                .ConfigureAwait(false))
            .ToDictionary(k => k.MessageId, v => v);

        var markedMessages = increment
            ? MarkAsViewed(selfUserId, channelId, validMessageIdList, messageViews)
            : [];
        var incrementedMessageIds = await IncrementViewsAsync(selfUserId, channelId, markedMessages);

        var linkedChannelId = await queryProcessor.ProcessAsync(new GetLinkedChannelIdQuery(channelId));
        var replies = messageViews.Count == 0
            ? new Dictionary<int, IReplyReadModel>()
            : (await queryProcessor.ProcessAsync(new GetRepliesQuery(channelId, messageViews.Keys.ToList())))
                .ToDictionary(k => k.MessageId, v => v);

        var messageViewsToClient = new List<IMessageViews>(messageIdList.Count);
        foreach (var messageId in messageIdList)
        {
            if (messageId <= 0 || !messageViews.TryGetValue(messageId, out var views))
            {
                messageViewsToClient.Add(new Schema.TMessageViews());
                continue;
            }

            replies.TryGetValue(messageId, out var reply);
            var recentRepliers = new List<IPeer>();
            if (reply?.RecentRepliers?.Count > 0)
            {
                recentRepliers.AddRange(reply.RecentRepliers.Select(peer => peer.ToPeer()));
            }

            messageViewsToClient.Add(new Schema.TMessageViews
            {
                Views = incrementedMessageIds.Contains(messageId) ? views.Views + 1 : views.Views,
                Replies = new TMessageReplies
                {
                    ChannelId = reply?.CommentChannelId ?? linkedChannelId,
                    Comments = linkedChannelId.HasValue,
                    Replies = reply?.Replies ?? 0,
                    RepliesPts = reply?.RepliesPts ?? 0,
                    MaxId = reply?.MaxId,
                    RecentRepliers = [.. recentRepliers]
                }
            });
        }

        return messageViewsToClient;
    }

    public void IncrementViews(long selfUserId, long channelId, int messageId)
    {
        Span<byte> key = stackalloc byte[FilterKeyLength];
        GenerateFilterKey(selfUserId, channelId, messageId, key);
        TryMarkAsViewed(key, out _);
    }

    public Task IncrementViewsIfNotIncrementedAsync(long selfUserId,
        long authKeyId,
        long channelId,
        int messageId)
    {
        IncrementViews(selfUserId, channelId, messageId);

        return Task.CompletedTask;
    }

    public void LoadViewsFilters()
    {
        lock (FilterLock)
        {
            for (var i = 0; i < FilterCount; i++)
            {
                LoadViewsFilterDataFromLocalCachedFile(i + 1, Filters[i]);
            }

            LoadViewsFilterState();
        }

        RotateIfNeeded(DateTime.UtcNow);
    }

    public void RotateIfNeeded(DateTime utcNow)
    {
        var today = utcNow.Date;
        lock (FilterLock)
        {
            var days = Math.Min((int)(today - _currentFilterDate).TotalDays, FilterCount);
            for (var i = 0; i < days; i++)
            {
                _currentIndex = (_currentIndex + 1) % FilterCount;
                Filters[_currentIndex].Clear();
            }

            if (today > _currentFilterDate)
            {
                _currentFilterDate = today;
                _filterFullLogged = false;
            }

            if (days > 0)
            {
                logger.LogInformation("The channel views count filter has been rotated to filter {Index}", _currentIndex + 1);
            }
        }
    }

    public void RotateDaily()
    {
        RotateIfNeeded(DateTime.UtcNow);
    }

    public void SaveViewsFilters()
    {
        byte[][] filterData;
        int currentIndex;
        DateTime currentFilterDate;
        lock (FilterLock)
        {
            // Snapshot filter data under lock so file I/O does not block concurrent view checks.
            filterData = Filters.Select(p => p.GetData().ToArray()).ToArray();
            currentIndex = _currentIndex;
            currentFilterDate = _currentFilterDate;
        }

        try
        {
            for (var i = 0; i < FilterCount; i++)
            {
                WriteFileAtomically(GetFilterFilePath($"{ViewsFilterFileName}_{i + 1}"), filterData[i]);
            }

            var state = $"{currentIndex},{currentFilterDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
            WriteFileAtomically(GetFilterFilePath(ViewsFilterStateFileName), Encoding.UTF8.GetBytes(state));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Save views filter failed");
        }
    }

    private List<(int MessageId, int FilterIndex)> MarkAsViewed(long selfUserId,
        long channelId,
        List<int> messageIdList,
        Dictionary<int, MessageView> messageViews)
    {
        var markedMessages = new List<(int MessageId, int FilterIndex)>();
        Span<byte> key = stackalloc byte[FilterKeyLength];
        foreach (var messageId in messageIdList)
        {
            if (markedMessages.Count >= MaxIncrementMessageCount)
            {
                break;
            }

            // Skip unknown messages so nonexistent ids cannot pollute the filter.
            if (!messageViews.ContainsKey(messageId))
            {
                continue;
            }

            GenerateFilterKey(selfUserId, channelId, messageId, key);
            if (TryMarkAsViewed(key, out var filterIndex))
            {
                markedMessages.Add((messageId, filterIndex));
            }
        }

        return markedMessages;
    }

    private async Task<HashSet<int>> IncrementViewsAsync(long selfUserId,
        long channelId,
        List<(int MessageId, int FilterIndex)> markedMessages)
    {
        var incrementedMessageIds = new HashSet<int>();
        if (markedMessages.Count == 0)
        {
            return incrementedMessageIds;
        }

        foreach (var (messageId, filterIndex) in markedMessages)
        {
            try
            {
                var command = new IncrementViewsCommand2(MessageId.Create(channelId, messageId));
                await commandBus.PublishAsync(command);
                incrementedMessageIds.Add(messageId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "IncrementViews failed for channel {ChannelId} message {MessageId}", channelId, messageId);
                UnmarkAsViewed(selfUserId, channelId, messageId, filterIndex);
            }
        }

        return incrementedMessageIds;
    }

    private bool TryMarkAsViewed(ReadOnlySpan<byte> key, out int filterIndex)
    {
        lock (FilterLock)
        {
            filterIndex = _currentIndex;
            foreach (var filter in Filters)
            {
                if (filter.Contains(key))
                {
                    return false;
                }
            }

            if (Filters[_currentIndex].Add(key))
            {
                return true;
            }

            if (!_filterFullLogged)
            {
                _filterFullLogged = true;
                logger.LogWarning("Channel message views filter {Index} is full", _currentIndex + 1);
            }

            return false;
        }
    }

    private static void UnmarkAsViewed(long selfUserId, long channelId, int messageId, int filterIndex)
    {
        Span<byte> key = stackalloc byte[FilterKeyLength];
        GenerateFilterKey(selfUserId, channelId, messageId, key);
        lock (FilterLock)
        {
            Filters[filterIndex].Delete(key);
        }
    }

    private static string GetFilterFilePath(string fileName) => Path.Combine("/tmp", fileName);

    private static void WriteFileAtomically(string path, byte[] data)
    {
        var tempPath = $"{path}.tmp";
        File.WriteAllBytes(tempPath, data);
        File.Move(tempPath, path, true);
    }

    private void LoadViewsFilterState()
    {
        try
        {
            var path = GetFilterFilePath(ViewsFilterStateFileName);
            if (!File.Exists(path))
            {
                return;
            }

            var parts = File.ReadAllText(path).Split(',');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) &&
                index is >= 0 and < FilterCount &&
                DateTime.TryParseExact(parts[1],
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var date))
            {
                _currentIndex = index;
                _currentFilterDate = date.Date;
            }
            else
            {
                logger.LogWarning("Channel message views filter state is invalid");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Load views filter state failed");
        }
    }

    private void LoadViewsFilterDataFromLocalCachedFile(int index, SimpleCuckooFilter filter)
    {
        try
        {
            var viewsFileName = GetFilterFilePath($"{ViewsFilterFileName}_{index}");
            if (File.Exists(viewsFileName))
            {
                var filterData = File.ReadAllBytes(viewsFileName);
                var isLoaded = filter.LoadData(filterData);
                if (isLoaded)
                {
                    logger.LogInformation("Channel message views filter {Index} loaded successfully, bytes: {Length}",
                        index,
                        filterData.Length);
                }
                else
                {
                    logger.LogWarning(
                        "Channel message views filter {Index} data failed to load, the filter's configuration parameters may have changed.",
                        index);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Load views filter data failed");
        }
    }
}
