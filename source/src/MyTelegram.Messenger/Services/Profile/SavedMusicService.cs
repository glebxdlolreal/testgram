using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Documents;

namespace MyTelegram.Messenger.Services.Profile;

public sealed record SavedMusicPageResult(int TotalCount, List<TDocument> Documents);

public interface ISavedMusicService
{
    Task<bool> SaveAsync(IRequestInput input, long documentId, long accessHash, long? afterDocumentId, bool unsave);
    Task<List<long>> GetIdsSortedAsync(long userId);
    Task<SavedMusicPageResult> GetPageAsync(long userId, int offset, int limit);
    Task<List<TDocument>> GetByIdsAsync(IRequestInput input, long userId, IReadOnlyList<(long DocumentId, long AccessHash)> requested);
    Task<TDocument?> GetFirstAsync(long userId);
}

public class SavedMusicService(
    IMongoDatabase database,
    IDocumentReader documentReader,
    IAccessHashHelper2 accessHashHelper,
    IObjectMessageSender objectMessageSender) : ISavedMusicService, ITransientDependency
{
    public const int MaxSavedMusicCount = 100;
    private const string CollectionName = "saved_music";

    public static bool IsValidMusicDocument(TDocument document)
    {
        var attributes = document.Attributes;
        if (attributes != null)
        {
            foreach (var attr in attributes)
            {
                if (attr is TDocumentAttributeAudio audio)
                {
                    return !audio.Voice;
                }
            }

            foreach (var attr in attributes)
            {
                if (attr is TDocumentAttributeVideo
                    or TDocumentAttributeSticker
                    or TDocumentAttributeImageSize
                    or TDocumentAttributeAnimated)
                {
                    return false;
                }
            }
        }

        return !string.IsNullOrEmpty(document.MimeType) &&
               document.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
    }

    public static (bool Succeeded, List<long> UpdatedIds) ComputeUpdatedOrder(
        IReadOnlyList<long> currentIds,
        long documentId,
        long? afterDocumentId,
        bool unsave,
        int maxCount = MaxSavedMusicCount)
    {
        var list = new List<long>(currentIds.Count + 1);
        var seen = new HashSet<long>();
        foreach (var id in currentIds)
        {
            if (seen.Add(id))
            {
                list.Add(id);
            }
        }

        if (unsave)
        {
            list.RemoveAll(id => id == documentId);
            return (true, list);
        }

        if (afterDocumentId.HasValue)
        {
            if (!list.Contains(afterDocumentId.Value))
            {
                return (false, list);
            }

            if (afterDocumentId.Value == documentId)
            {
                return (true, list);
            }

            list.RemoveAll(id => id == documentId);
            var afterIndex = list.IndexOf(afterDocumentId.Value);
            list.Insert(afterIndex + 1, documentId);
        }
        else
        {
            list.RemoveAll(id => id == documentId);
            list.Insert(0, documentId);
        }

        if (list.Count > maxCount)
        {
            list.RemoveRange(maxCount, list.Count - maxCount);
        }

        return (true, list);
    }

    public async Task<bool> SaveAsync(IRequestInput input, long documentId, long accessHash, long? afterDocumentId, bool unsave)
    {
        var docReadModel = await documentReader.GetAsync(documentId);
        if (!unsave)
        {
            if (docReadModel == null ||
                !await accessHashHelper.IsAccessHashValidAsync(input, documentId, accessHash, AccessHashType.Document))
            {
                RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
            }

            var mapped = documentReader.Map(docReadModel!);
            if (!IsValidMusicDocument(mapped))
            {
                RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
            }
        }
        else if (accessHash != 0 &&
                 !await accessHashHelper.IsAccessHashValidAsync(input, documentId, accessHash, AccessHashType.Document))
        {
            RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
        }

        var collection = database.GetCollection<BsonDocument>(CollectionName);
        var userFilter = Builders<BsonDocument>.Filter.Eq("UserId", input.UserId);
        var existingDocs = await collection.Find(userFilter)
            .Sort(Builders<BsonDocument>.Sort.Ascending("Order"))
            .ToListAsync();

        var currentIds = new List<long>(existingDocs.Count);
        var existingDates = new Dictionary<long, int>();
        var duplicateRowIds = new List<BsonValue>();
        var seenDocIds = new HashSet<long>();

        foreach (var row in existingDocs)
        {
            var docId = GetInt64(row, "DocumentId");
            if (!seenDocIds.Add(docId))
            {
                if (row.TryGetValue("_id", out var dupId))
                {
                    duplicateRowIds.Add(dupId);
                }

                continue;
            }

            currentIds.Add(docId);
            existingDates[docId] = GetInt32(row, "Date");
        }

        var (succeeded, updatedIds) = ComputeUpdatedOrder(currentIds, documentId, afterDocumentId, unsave);
        if (!succeeded)
        {
            return false;
        }

        if (duplicateRowIds.Count > 0)
        {
            await collection.DeleteManyAsync(Builders<BsonDocument>.Filter.In("_id", duplicateRowIds));
        }

        var updatedSet = updatedIds.ToHashSet();
        var removedIds = currentIds.Where(id => !updatedSet.Contains(id)).ToList();
        if (removedIds.Count > 0)
        {
            await collection.DeleteManyAsync(
                userFilter & Builders<BsonDocument>.Filter.In("DocumentId", removedIds));
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (updatedIds.Count > 0)
        {
            var models = new List<WriteModel<BsonDocument>>(updatedIds.Count);
            for (var i = 0; i < updatedIds.Count; i++)
            {
                var docId = updatedIds[i];
                var date = existingDates.TryGetValue(docId, out var existingDate) && existingDate > 0
                    ? existingDate
                    : now;
                var filter = userFilter & Builders<BsonDocument>.Filter.Eq("DocumentId", docId);
                var update = Builders<BsonDocument>.Update
                    .Set("UserId", input.UserId)
                    .Set("DocumentId", docId)
                    .Set("Date", date)
                    .Set("Order", i);
                models.Add(new UpdateOneModel<BsonDocument>(filter, update) { IsUpsert = true });
            }

            await collection.BulkWriteAsync(models, new BulkWriteOptions { IsOrdered = true });
        }

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = input.UserId }),
            Users = [],
            Chats = [],
            Date = now
        };
        await objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);

        return true;
    }

    public async Task<List<long>> GetIdsSortedAsync(long userId)
    {
        var orderedIds = await GetOrderedIdsAsync(userId);
        if (orderedIds.Count == 0)
        {
            return [];
        }

        var existing = await documentReader.GetAsync(orderedIds);
        return orderedIds
            .Where(existing.ContainsKey)
            .OrderBy(id => unchecked((ulong)id))
            .ToList();
    }

    public async Task<SavedMusicPageResult> GetPageAsync(long userId, int offset, int limit)
    {
        var orderedIds = await GetOrderedIdsAsync(userId);
        if (orderedIds.Count == 0)
        {
            return new SavedMusicPageResult(0, []);
        }

        var readModels = await documentReader.GetAsync(orderedIds);
        var validIds = orderedIds.Where(readModels.ContainsKey).ToList();
        var totalCount = validIds.Count;
        if (offset >= totalCount)
        {
            return new SavedMusicPageResult(totalCount, []);
        }

        var pageDocs = validIds
            .Skip(offset)
            .Take(limit)
            .Select(id => documentReader.Map(readModels[id]))
            .ToList();

        return new SavedMusicPageResult(totalCount, pageDocs);
    }

    public async Task<List<TDocument>> GetByIdsAsync(IRequestInput input, long userId, IReadOnlyList<(long DocumentId, long AccessHash)> requested)
    {
        if (requested.Count == 0)
        {
            return [];
        }

        var orderedIds = await GetOrderedIdsAsync(userId);
        if (orderedIds.Count == 0)
        {
            return [];
        }

        var savedSet = orderedIds.ToHashSet();
        var candidateIds = requested
            .Select(r => r.DocumentId)
            .Where(savedSet.Contains)
            .Distinct()
            .ToList();
        if (candidateIds.Count == 0)
        {
            return [];
        }

        var readModels = await documentReader.GetAsync(candidateIds);
        var result = new List<TDocument>(candidateIds.Count);
        var emitted = new HashSet<long>();
        foreach (var (docId, accessHash) in requested)
        {
            if (!savedSet.Contains(docId) || !emitted.Add(docId))
            {
                continue;
            }

            if (readModels.TryGetValue(docId, out var readModel) &&
                await accessHashHelper.IsAccessHashValidAsync(input, docId, accessHash, AccessHashType.Document))
            {
                result.Add(documentReader.Map(readModel));
            }
        }

        return result;
    }

    public async Task<TDocument?> GetFirstAsync(long userId)
    {
        var orderedIds = await GetOrderedIdsAsync(userId);
        if (orderedIds.Count == 0)
        {
            return null;
        }

        var readModels = await documentReader.GetAsync(orderedIds);
        foreach (var docId in orderedIds)
        {
            if (readModels.TryGetValue(docId, out var readModel))
            {
                return documentReader.Map(readModel);
            }
        }

        return null;
    }

    private async Task<List<long>> GetOrderedIdsAsync(long userId)
    {
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        var rows = await collection.Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .Sort(Builders<BsonDocument>.Sort.Ascending("Order"))
            .ToListAsync();

        var result = new List<long>(rows.Count);
        var seen = new HashSet<long>();
        foreach (var row in rows)
        {
            var docId = GetInt64(row, "DocumentId");
            if (docId != 0 && seen.Add(docId))
            {
                result.Add(docId);
            }
        }

        return result;
    }

    private static long GetInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            _ => 0
        };
    }

    private static int GetInt32(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => (int)value.AsInt64,
            _ => 0
        };
    }
}
