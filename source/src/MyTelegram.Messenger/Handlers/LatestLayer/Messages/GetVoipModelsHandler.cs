using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Documents;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Returns VoIP audio processing models newer than the caller's <c>version</c>.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getVoipModels" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetVoipModelsHandler(
    IMongoDatabase mongoDatabase,
    IDocumentReader documentReader,
    IAccessHashHelper2 accessHashHelper2,
    IFileReferenceHelper fileReferenceHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetVoipModels, TVector<MyTelegram.Schema.IVoipModel>>
{
    public const string CollectionName = "voip_models";

    protected override async Task<TVector<MyTelegram.Schema.IVoipModel>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetVoipModels obj)
    {
        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var rows = await collection
            .Find(Builders<BsonDocument>.Filter.Gt("version", obj.Version))
            .Sort(Builders<BsonDocument>.Sort.Ascending("version"))
            .ToListAsync();

        if (rows.Count == 0)
        {
            return new TVector<MyTelegram.Schema.IVoipModel>();
        }

        var entries = new List<(long DocumentId, int Version)>(rows.Count);
        var documentIds = new HashSet<long>();
        foreach (var row in rows)
        {
            var documentId = ReadInt64(row, "document_id");
            var version = (int)ReadInt64(row, "version");
            if (documentId <= 0 || version <= obj.Version)
            {
                continue;
            }

            entries.Add((documentId, version));
            documentIds.Add(documentId);
        }

        if (documentIds.Count == 0)
        {
            return new TVector<MyTelegram.Schema.IVoipModel>();
        }

        var documents = await documentReader.GetAsync(documentIds);
        var result = new TVector<MyTelegram.Schema.IVoipModel>();

        foreach (var (documentId, version) in entries)
        {
            if (!documents.TryGetValue(documentId, out var docReadModel))
            {
                continue;
            }

            var mapped = documentReader.Map(docReadModel);
            mapped.AccessHash = accessHashHelper2.GenerateAccessHash(
                input.UserId,
                input.AccessHashKeyId,
                docReadModel.DocumentId,
                AccessHashType.Document);
            mapped.FileReference = fileReferenceHelper.Create(AccessHashType.Document, docReadModel.DocumentId);

            result.Add(new TVoipModel
            {
                Document = mapped,
                Version = version
            });
        }

        return result;
    }

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => 0
        };
    }
}
