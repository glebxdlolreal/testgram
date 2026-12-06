using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Services.Impl;

/// <summary>
/// MongoDB-backed service for Saved Messages subdialogs (<c>parent_peer == null</c>) and pinned order.
/// Reads lightweight projections from <c>eventflow-messagereadmodel</c> (never mutating it) and stores
/// user-scoped pinned order in <c>saved_dialog_pins</c>.
/// See https://corefork.telegram.org/api/saved-messages
/// </summary>
public class SavedDialogAppService(IMongoDatabase database) : ISavedDialogAppService, ITransientDependency
{
    private const string PinsCollectionName = "saved_dialog_pins";
    private const string MessagesCollectionName = "eventflow-messagereadmodel";

    private IMongoCollection<BsonDocument> PinsCollection => database.GetCollection<BsonDocument>(PinsCollectionName);
    private IMongoCollection<BsonDocument> MessagesCollection => database.GetCollection<BsonDocument>(MessagesCollectionName);

    public async Task<List<Peer>> GetPinnedPeersAsync(long userId)
    {
        var doc = await PinsCollection.Find(Builders<BsonDocument>.Filter.Eq("_id", userId)).FirstOrDefaultAsync();
        if (doc == null || !doc.TryGetValue("PinnedPeers", out var value) || !value.IsBsonArray)
        {
            return [];
        }

        var result = new List<Peer>();
        var seen = new HashSet<(PeerType, long)>();
        foreach (var item in value.AsBsonArray)
        {
            if (item is not BsonDocument peerDoc)
            {
                continue;
            }

            var peer = ReadPeer(peerDoc);
            if (peer == null)
            {
                continue;
            }

            var normalized = SavedMessagesHelper.NormalizeSavedPeer(peer, userId);
            if (seen.Add((normalized.PeerType, normalized.PeerId)))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    public async Task<bool> HasSavedDialogAsync(long userId, Peer savedPeer)
    {
        var normalized = SavedMessagesHelper.NormalizeSavedPeer(savedPeer, userId);
        var entries = await LoadSavedMessageEntriesAsync(userId);
        return entries.Any(e => e.SavedPeer.PeerType == normalized.PeerType && e.SavedPeer.PeerId == normalized.PeerId);
    }

    public async Task SetPinnedPeerAsync(long userId, Peer savedPeer, bool pinned, int maxPinnedLimit)
    {
        var normalized = SavedMessagesHelper.NormalizeSavedPeer(savedPeer, userId);
        var current = await GetPinnedPeersAsync(userId);
        var existingIndex = current.FindIndex(p => p.PeerType == normalized.PeerType && p.PeerId == normalized.PeerId);

        if (pinned)
        {
            if (existingIndex >= 0)
            {
                return;
            }

            if (!await HasSavedDialogAsync(userId, normalized))
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            // Prune any stale pinned dialogs before enforcing the limit so deleted topics never block pinning.
            var existingDialogs = await BuildAllSavedDialogSummariesMapAsync(userId);
            current = current.Where(p => existingDialogs.ContainsKey((p.PeerType, p.PeerId))).ToList();

            if (current.Count >= maxPinnedLimit)
            {
                RpcErrors.RpcErrors400.PinnedDialogsTooMuch.ThrowRpcError();
            }

            current.Insert(0, normalized);
        }
        else
        {
            if (existingIndex < 0)
            {
                return;
            }

            current.RemoveAt(existingIndex);
        }

        await SavePinnedPeersAsync(userId, current);
    }

    public async Task<List<Peer>> ReorderPinnedPeersAsync(
        long userId,
        IReadOnlyList<Peer> order,
        bool force,
        int maxPinnedLimit)
    {
        var deduped = new List<Peer>(order.Count);
        var seen = new HashSet<(PeerType, long)>();
        foreach (var peer in order)
        {
            var normalized = SavedMessagesHelper.NormalizeSavedPeer(peer, userId);
            if (seen.Add((normalized.PeerType, normalized.PeerId)))
            {
                deduped.Add(normalized);
            }
        }

        var existingDialogs = await BuildAllSavedDialogSummariesMapAsync(userId);
        var currentPinned = (await GetPinnedPeersAsync(userId))
            .Where(p => existingDialogs.ContainsKey((p.PeerType, p.PeerId)))
            .ToList();

        List<Peer> updated;
        if (force)
        {
            // Keep only peers that exist as saved dialogs (or reject missing peers? Telegram silently
            // ignores invalid/missing peers or validates limit; rejecting non-existent ones would break
            // stale client caches, whereas enforcing the pinned limit matches server spec).
            updated = deduped
                .Where(p => existingDialogs.ContainsKey((p.PeerType, p.PeerId)))
                .ToList();

            if (updated.Count > maxPinnedLimit)
            {
                RpcErrors.RpcErrors400.PinnedDialogsTooMuch.ThrowRpcError();
            }
        }
        else
        {
            var currentSet = currentPinned.Select(p => (p.PeerType, p.PeerId)).ToHashSet();
            updated = new List<Peer>(currentPinned.Count);
            var placed = new HashSet<(PeerType, long)>();

            foreach (var peer in deduped)
            {
                var key = (peer.PeerType, peer.PeerId);
                if (currentSet.Contains(key) && placed.Add(key))
                {
                    updated.Add(peer);
                }
            }

            foreach (var peer in currentPinned)
            {
                var key = (peer.PeerType, peer.PeerId);
                if (placed.Add(key))
                {
                    updated.Add(peer);
                }
            }
        }

        await SavePinnedPeersAsync(userId, updated);
        return updated;
    }

    public async Task<List<Peer>> PruneEmptyPinnedPeersAsync(long userId)
    {
        var currentPinned = await GetPinnedPeersAsync(userId);
        if (currentPinned.Count == 0)
        {
            return [];
        }

        var existingDialogs = await BuildAllSavedDialogSummariesMapAsync(userId);
        var remaining = new List<Peer>(currentPinned.Count);
        var removed = new List<Peer>();

        foreach (var peer in currentPinned)
        {
            if (existingDialogs.ContainsKey((peer.PeerType, peer.PeerId)))
            {
                remaining.Add(peer);
            }
            else
            {
                removed.Add(peer);
            }
        }

        if (removed.Count > 0)
        {
            await SavePinnedPeersAsync(userId, remaining);
        }

        return removed;
    }

    public async Task<SavedDialogsPageResult> GetSavedDialogsPageAsync(
        long userId,
        bool excludePinned,
        int offsetDate,
        int offsetId,
        Peer? offsetPeer,
        int limit)
    {
        var clampedLimit = ClampLimit(limit);
        var allMap = await BuildAllSavedDialogSummariesMapAsync(userId);
        var pinnedPeers = await GetPinnedPeersAsync(userId);

        var validPinnedPeers = new List<Peer>(pinnedPeers.Count);
        var pinnedSet = new HashSet<(PeerType, long)>();
        foreach (var peer in pinnedPeers)
        {
            var key = (peer.PeerType, peer.PeerId);
            if (allMap.ContainsKey(key) && pinnedSet.Add(key))
            {
                validPinnedPeers.Add(peer);
            }
        }

        if (validPinnedPeers.Count != pinnedPeers.Count)
        {
            await SavePinnedPeersAsync(userId, validPinnedPeers);
        }

        var pinnedDialogs = validPinnedPeers
            .Select(p => allMap[(p.PeerType, p.PeerId)] with { Pinned = true })
            .ToList();

        var unpinnedDialogs = allMap.Values
            .Where(d => !pinnedSet.Contains((d.Peer.PeerType, d.Peer.PeerId)))
            .OrderByDescending(d => d.Date)
            .ThenByDescending(d => d.TopMessageId)
            .ToList();

        // Clients send different initial-page cursors:
        // - Telethon / standard: offset_date=0, offset_id=0, offset_peer=Empty
        // - TDLib: offset_date=INT_MAX, offset_id=0, offset_peer=Empty, exclude_pinned=true
        // - Android: offset_date=0, offset_id=INT_MAX, offset_peer=Empty, exclude_pinned=false
        var hasOffsetPeer = offsetPeer != null && offsetPeer.PeerType != PeerType.Empty && offsetPeer.PeerType != PeerType.Unknown;
        var hasOffsetDate = offsetDate > 0 && offsetDate < int.MaxValue;
        var hasOffsetId = offsetId > 0 && offsetId < int.MaxValue;
        var isInitialPage = !hasOffsetPeer && !hasOffsetDate && !hasOffsetId;

        var totalCount = excludePinned ? unpinnedDialogs.Count : pinnedDialogs.Count + unpinnedDialogs.Count;

        List<SavedDialogSummary> candidates;
        if (isInitialPage)
        {
            candidates = excludePinned
                ? unpinnedDialogs
                : [.. pinnedDialogs, .. unpinnedDialogs];
        }
        else
        {
            // Subsequent pages paginate strictly over unpinned dialogs ordered by (Date DESC, TopMessageId DESC).
            var normalizedOffsetPeer = hasOffsetPeer
                ? SavedMessagesHelper.NormalizeSavedPeer(offsetPeer!, userId)
                : null;

            candidates = PaginateUnpinnedDialogs(unpinnedDialogs, offsetDate, offsetId, normalizedOffsetPeer);
        }

        var page = candidates.Take(clampedLimit).ToList();
        var hasMore = candidates.Count > page.Count;

        return new SavedDialogsPageResult(page, totalCount, hasMore);
    }

    public async Task<List<SavedDialogSummary>> GetSavedDialogsByPeersAsync(long userId, IReadOnlyList<Peer> peers)
    {
        if (peers.Count == 0)
        {
            return [];
        }

        var allMap = await BuildAllSavedDialogSummariesMapAsync(userId);
        var pinnedSet = (await GetPinnedPeersAsync(userId))
            .Select(p => (p.PeerType, p.PeerId))
            .ToHashSet();

        var result = new List<SavedDialogSummary>();
        var seen = new HashSet<(PeerType, long)>();
        foreach (var peer in peers)
        {
            var normalized = SavedMessagesHelper.NormalizeSavedPeer(peer, userId);
            var key = (normalized.PeerType, normalized.PeerId);
            if (seen.Add(key) && allMap.TryGetValue(key, out var summary))
            {
                result.Add(summary with { Pinned = pinnedSet.Contains(key) });
            }
        }

        return result;
    }

    public async Task<List<SavedDialogSummary>> GetPinnedSavedDialogsAsync(long userId)
    {
        var allMap = await BuildAllSavedDialogSummariesMapAsync(userId);
        var pinnedPeers = await GetPinnedPeersAsync(userId);

        var result = new List<SavedDialogSummary>(pinnedPeers.Count);
        var validPeers = new List<Peer>(pinnedPeers.Count);
        foreach (var peer in pinnedPeers)
        {
            var key = (peer.PeerType, peer.PeerId);
            if (allMap.TryGetValue(key, out var summary))
            {
                validPeers.Add(peer);
                result.Add(summary with { Pinned = true });
            }
        }

        if (validPeers.Count != pinnedPeers.Count)
        {
            await SavePinnedPeersAsync(userId, validPeers);
        }

        return result;
    }

    public async Task<SavedHistoryPageResult> GetSavedHistoryAsync(
        long userId,
        Peer savedPeer,
        int offsetId,
        int offsetDate,
        int addOffset,
        int limit,
        int maxId,
        int minId)
    {
        var clampedLimit = ClampLimit(limit);
        var normalized = SavedMessagesHelper.NormalizeSavedPeer(savedPeer, userId);
        var allEntries = await LoadSavedMessageEntriesAsync(userId);

        // Entries matching this saved dialog, sorted newest-first (MessageId DESC).
        var dialogEntries = allEntries
            .Where(e => e.SavedPeer.PeerType == normalized.PeerType && e.SavedPeer.PeerId == normalized.PeerId)
            .OrderByDescending(e => e.MessageId)
            .ToList();

        var totalCount = dialogEntries.Count;
        if (totalCount == 0)
        {
            return new SavedHistoryPageResult([], 0, false);
        }

        var pageIds = SliceHistory(dialogEntries, offsetId, offsetDate, addOffset, clampedLimit, maxId, minId, out var hasMore);
        return new SavedHistoryPageResult(pageIds, totalCount, hasMore);
    }

    public async Task<SavedHistoryDeleteBatch> GetSavedMessagesForDeleteAsync(
        long userId,
        Peer savedPeer,
        int maxId,
        int minDate,
        int maxDate,
        int pageSize)
    {
        var normalized = SavedMessagesHelper.NormalizeSavedPeer(savedPeer, userId);
        var allEntries = await LoadSavedMessageEntriesAsync(userId);

        var matching = allEntries
            .Where(e => e.SavedPeer.PeerType == normalized.PeerType && e.SavedPeer.PeerId == normalized.PeerId)
            .Where(e => maxId <= 0 || e.MessageId <= maxId)
            .Where(e => minDate <= 0 || e.Date >= minDate)
            .Where(e => maxDate <= 0 || e.Date <= maxDate)
            .OrderByDescending(e => e.MessageId)
            .ToList();

        if (matching.Count == 0)
        {
            return new SavedHistoryDeleteBatch([], false, 0, false);
        }

        var hasMore = matching.Count > pageSize;
        var batch = matching.Take(pageSize).ToList();
        var deletingIds = batch.Select(e => e.MessageId).ToHashSet();

        var newTopMessageId = allEntries
            .Where(e => !deletingIds.Contains(e.MessageId))
            .Select(e => e.MessageId)
            .DefaultIfEmpty(0)
            .Max();

        var hasReactionTags = batch.Any(e => e.HasReactions);
        var items = batch
            .Select(e => new MessageItemToBeDeleted(userId, e.MessageId, e.ToPeerType, e.ToPeerId))
            .ToList();

        return new SavedHistoryDeleteBatch(items, hasMore, newTopMessageId, hasReactionTags);
    }

    /// <summary>
    /// Computes the saved dialogs hash matching Android's <c>SavedMessagesController.calcHash</c>:
    /// unsigned <see cref="VectorHashHelper"/> over <c>(pinned ? 1 : 0, |peerId|, topMessageId, editDate ?? date)</c>.
    /// </summary>
    public long ComputeSavedDialogsHash(IReadOnlyList<SavedDialogSummary> dialogs)
    {
        return ComputeSavedDialogsHashStatic(dialogs);
    }

    public static long ComputeSavedDialogsHashStatic(IReadOnlyList<SavedDialogSummary> dialogs)
    {
        var acc = 0UL;
        foreach (var dialog in dialogs)
        {
            acc = VectorHashHelper.Mix(acc, dialog.Pinned ? 1L : 0L);
            acc = VectorHashHelper.Mix(acc, Math.Abs(dialog.Peer.PeerId));
            acc = VectorHashHelper.Mix(acc, dialog.TopMessageId);
            acc = VectorHashHelper.Mix(acc, dialog.EditDate ?? dialog.Date);
        }

        return (long)acc;
    }

    internal static List<SavedDialogSummary> PaginateUnpinnedDialogs(
        IReadOnlyList<SavedDialogSummary> unpinnedDesc,
        int offsetDate,
        int offsetId,
        Peer? normalizedOffsetPeer)
    {
        var hasOffsetDate = offsetDate > 0 && offsetDate < int.MaxValue;
        var hasOffsetId = offsetId > 0 && offsetId < int.MaxValue;

        if (!hasOffsetDate && !hasOffsetId && normalizedOffsetPeer == null)
        {
            return unpinnedDesc.ToList();
        }

        // If an exact cursor peer is found in the list, start strictly after it.
        if (normalizedOffsetPeer != null)
        {
            for (var i = 0; i < unpinnedDesc.Count; i++)
            {
                var d = unpinnedDesc[i];
                if (d.Peer.PeerType == normalizedOffsetPeer.PeerType && d.Peer.PeerId == normalizedOffsetPeer.PeerId)
                {
                    return unpinnedDesc.Skip(i + 1).ToList();
                }
            }
        }

        return unpinnedDesc.Where(d =>
        {
            if (hasOffsetDate)
            {
                if (d.Date < offsetDate)
                {
                    return true;
                }

                if (d.Date > offsetDate)
                {
                    return false;
                }

                return !hasOffsetId || d.TopMessageId < offsetId;
            }

            if (hasOffsetId)
            {
                return d.TopMessageId < offsetId;
            }

            return true;
        }).ToList();
    }

    /// <summary>
    /// Slices a newest-first (MessageId DESC) message list using Telegram's <c>getHistory</c> /
    /// <c>getSavedHistory</c> pagination semantics, including negative <paramref name="addOffset"/>
    /// (used by TDLib's <c>GetSavedMessageByDateQuery</c> and Android's <c>hasSavedMessages</c>).
    /// </summary>
    internal static List<int> SliceHistory(
        IReadOnlyList<SavedMessageEntry> entriesDesc,
        int offsetId,
        int offsetDate,
        int addOffset,
        int limit,
        int maxId,
        int minId,
        out bool hasMore)
    {
        // Anchor index in entriesDesc (index 0 = newest message, index N-1 = oldest message).
        // Everything at index >= anchorIndex is older than (or at) the cursor; index < anchorIndex is newer.
        int anchorIndex;
        if (offsetId > 0 && offsetId < int.MaxValue)
        {
            anchorIndex = entriesDesc.Count;
            for (var i = 0; i < entriesDesc.Count; i++)
            {
                if (entriesDesc[i].MessageId < offsetId)
                {
                    anchorIndex = i;
                    break;
                }
            }
        }
        else if (offsetDate > 0 && offsetDate < int.MaxValue)
        {
            anchorIndex = entriesDesc.Count;
            for (var i = 0; i < entriesDesc.Count; i++)
            {
                if (entriesDesc[i].Date <= offsetDate)
                {
                    anchorIndex = i;
                    break;
                }
            }
        }
        else
        {
            // offsetId is 0 or int.MaxValue, offsetDate is 0 or int.MaxValue => anchor at newest (index 0).
            anchorIndex = 0;
        }

        // Shift by addOffset: positive moves deeper into older messages; negative moves toward newer messages.
        var startIndex = anchorIndex + addOffset;
        var effectiveLimit = limit;

        if (startIndex < 0)
        {
            // When addOffset shifts past index 0 (e.g., offset_id=INT_MAX, add_offset=-1, limit=1 on Android),
            // Telegram returns from index 0: if addOffset was purely negative from the top of the list and
            // offsetId/offsetDate were unset/INT_MAX, Android still expects the latest message when limit == 1.
            var fromTopSentinel = (offsetId <= 0 || offsetId == int.MaxValue) &&
                                  (offsetDate <= 0 || offsetDate == int.MaxValue);
            if (fromTopSentinel)
            {
                startIndex = 0;
            }
            else
            {
                effectiveLimit = Math.Max(0, limit + startIndex);
                startIndex = 0;
            }
        }

        if (startIndex >= entriesDesc.Count || effectiveLimit <= 0)
        {
            hasMore = false;
            return [];
        }

        var result = new List<int>(Math.Min(effectiveLimit, entriesDesc.Count - startIndex));
        var lastTakenIndex = startIndex - 1;
        for (var i = startIndex; i < entriesDesc.Count && result.Count < effectiveLimit; i++)
        {
            var entry = entriesDesc[i];
            if (maxId > 0 && entry.MessageId >= maxId)
            {
                continue;
            }

            if (minId > 0 && entry.MessageId <= minId)
            {
                break;
            }

            result.Add(entry.MessageId);
            lastTakenIndex = i;
        }

        hasMore = false;
        for (var i = lastTakenIndex + 1; i < entriesDesc.Count; i++)
        {
            var entry = entriesDesc[i];
            if (maxId > 0 && entry.MessageId >= maxId)
            {
                continue;
            }

            if (minId > 0 && entry.MessageId <= minId)
            {
                break;
            }

            hasMore = true;
            break;
        }

        return result;
    }

    private async Task<Dictionary<(PeerType, long), SavedDialogSummary>> BuildAllSavedDialogSummariesMapAsync(long userId)
    {
        var entries = await LoadSavedMessageEntriesAsync(userId);
        var map = new Dictionary<(PeerType, long), SavedDialogSummary>();

        foreach (var entry in entries)
        {
            var key = (entry.SavedPeer.PeerType, entry.SavedPeer.PeerId);
            if (!map.TryGetValue(key, out var existing) || entry.MessageId > existing.TopMessageId)
            {
                map[key] = new SavedDialogSummary(
                    entry.SavedPeer,
                    false,
                    entry.MessageId,
                    entry.Date,
                    entry.EditDate);
            }
        }

        return map;
    }

    private async Task<List<SavedMessageEntry>> LoadSavedMessageEntriesAsync(long userId)
    {
        var filter = BuildSavedMessagesMongoFilter(userId);
        var projection = Builders<BsonDocument>.Projection
            .Include("MessageId")
            .Include("Date")
            .Include("EditDate")
            .Include("ToPeerType")
            .Include("ToPeerId")
            .Include("SavedPeerId")
            .Include("FwdHeader")
            .Include("Reactions");

        var docs = await MessagesCollection.Find(filter).Project(projection).ToListAsync();
        var entries = new List<SavedMessageEntry>(docs.Count);

        foreach (var doc in docs)
        {
            var messageId = GetInt32(doc, "MessageId");
            var date = GetInt32(doc, "Date");
            var editDate = GetNullableInt32(doc, "EditDate");
            var toPeerType = (PeerType)GetInt32(doc, "ToPeerType");
            var toPeerId = GetInt64(doc, "ToPeerId");
            var savedPeerId = doc.TryGetValue("SavedPeerId", out var spVal) && spVal.IsBsonDocument
                ? ReadPeer(spVal.AsBsonDocument)
                : null;
            var fwdHeader = doc.TryGetValue("FwdHeader", out var fwdVal) && fwdVal.IsBsonDocument
                ? ReadMinimalFwdHeader(fwdVal.AsBsonDocument)
                : null;
            var hasReactions = doc.TryGetValue("Reactions", out var rxVal) && rxVal.IsBsonArray && rxVal.AsBsonArray.Count > 0;

            var effectiveSavedPeer = SavedMessagesHelper.ResolveEffectiveSavedPeer(userId, savedPeerId, fwdHeader);
            entries.Add(new SavedMessageEntry(messageId, date, editDate, toPeerType, toPeerId, effectiveSavedPeer, hasReactions));
        }

        return entries;
    }

    internal static FilterDefinition<BsonDocument> BuildSavedMessagesMongoFilter(long userId)
    {
        var fb = Builders<BsonDocument>.Filter;
        return fb.And(
            fb.Eq("OwnerPeerId", userId),
            fb.Eq("ToPeerId", userId),
            fb.In("ToPeerType", new[] { (int)PeerType.Self, (int)PeerType.User }),
            fb.Ne("IsQuickReplyMessage", true),
            fb.Ne("SendMessageType", (int)SendMessageType.MessageService));
    }

    private async Task SavePinnedPeersAsync(long userId, IReadOnlyList<Peer> peers)
    {
        var array = new BsonArray(peers.Select(p => new BsonDocument
        {
            { "PeerType", (int)p.PeerType },
            { "PeerId", p.PeerId }
        }));

        var update = Builders<BsonDocument>.Update
            .Set("PinnedPeers", array)
            .Set("UpdatedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        await PinsCollection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", userId),
            update,
            new UpdateOptions { IsUpsert = true });
    }

    internal static Peer? ReadPeer(BsonDocument doc)
    {
        if (!doc.TryGetValue("PeerType", out var ptVal) || !doc.TryGetValue("PeerId", out var pidVal))
        {
            return null;
        }

        PeerType peerType;
        if (ptVal.IsInt32)
        {
            peerType = (PeerType)ptVal.AsInt32;
        }
        else if (ptVal.IsInt64)
        {
            peerType = (PeerType)(int)ptVal.AsInt64;
        }
        else if (ptVal.IsString && Enum.TryParse<PeerType>(ptVal.AsString, true, out var parsed))
        {
            peerType = parsed;
        }
        else
        {
            return null;
        }

        var peerId = pidVal.IsInt64 ? pidVal.AsInt64 : pidVal.IsInt32 ? pidVal.AsInt32 : 0L;
        if (peerType == PeerType.Empty || peerType == PeerType.Unknown || peerId == 0)
        {
            return null;
        }

        return new Peer(peerType, peerId);
    }

    internal static MessageFwdHeader ReadMinimalFwdHeader(BsonDocument doc)
    {
        var savedFromPeer = doc.TryGetValue("SavedFromPeer", out var sfpVal) && sfpVal.IsBsonDocument
            ? ReadPeer(sfpVal.AsBsonDocument)
            : null;
        var fromId = doc.TryGetValue("FromId", out var fiVal) && fiVal.IsBsonDocument
            ? ReadPeer(fiVal.AsBsonDocument)
            : null;
        var savedFromName = doc.TryGetValue("SavedFromName", out var sfnVal) && sfnVal.IsString
            ? sfnVal.AsString
            : null;
        var fromName = doc.TryGetValue("FromName", out var fnVal) && fnVal.IsString
            ? fnVal.AsString
            : null;

        return new MessageFwdHeader
        {
            SavedFromPeer = savedFromPeer,
            FromId = fromId,
            SavedFromName = savedFromName,
            FromName = fromName
        };
    }

    private static int ClampLimit(int limit)
    {
        if (limit <= 0)
        {
            return 20;
        }

        return Math.Min(limit, 100);
    }

    private static int GetInt32(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.IsInt32 ? val.AsInt32 : val.IsInt64 ? (int)val.AsInt64 : 0;
    }

    private static int? GetNullableInt32(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return null;
        }

        return val.IsInt32 ? val.AsInt32 : val.IsInt64 ? (int)val.AsInt64 : null;
    }

    private static long GetInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.IsInt64 ? val.AsInt64 : val.IsInt32 ? val.AsInt32 : 0;
    }

    internal sealed record SavedMessageEntry(
        int MessageId,
        int Date,
        int? EditDate,
        PeerType ToPeerType,
        long ToPeerId,
        Peer SavedPeer,
        bool HasReactions);
}
