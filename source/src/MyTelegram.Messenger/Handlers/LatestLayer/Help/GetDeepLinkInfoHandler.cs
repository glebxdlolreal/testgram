using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

[BsonIgnoreExtraElements]
internal sealed class DeepLinkInfoDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool UpdateApp { get; set; }
    public byte[]? EntitiesBytes { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Get info about an unsupported deep link, see <a href="https://corefork.telegram.org/api/links#unsupported-links">here for more info »</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getDeepLinkInfo"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class GetDeepLinkInfoHandler(
    IMongoDatabase mongoDatabase,
    IOptionsMonitor<HelpBrandingOptions>? brandingOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetDeepLinkInfo, MyTelegram.Schema.Help.IDeepLinkInfo>
{
    public const string CollectionName = "deep_link_infos";

    protected override async Task<MyTelegram.Schema.Help.IDeepLinkInfo> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestGetDeepLinkInfo obj)
    {
        var rawPath = (obj.Path ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(rawPath))
        {
            return new TDeepLinkInfoEmpty();
        }

        // Normalize leading slashes and optional tg:// prefix.
        var normalized = NormalizePath(rawPath);
        if (string.IsNullOrEmpty(normalized))
        {
            return new TDeepLinkInfoEmpty();
        }

        var queryIdx = normalized.IndexOf('?');
        var basePath = queryIdx >= 0 ? normalized[..queryIdx] : normalized;

        var candidates = new List<string> { normalized };
        if (!string.Equals(basePath, normalized, StringComparison.Ordinal))
        {
            candidates.Add(basePath);
        }

        var collection = mongoDatabase.GetCollection<DeepLinkInfoDocument>(CollectionName);
        var filter = Builders<DeepLinkInfoDocument>.Filter.And(
            Builders<DeepLinkInfoDocument>.Filter.In(x => x.Path, candidates),
            Builders<DeepLinkInfoDocument>.Filter.Ne(x => x.Enabled, false));

        var matches = await collection.Find(filter).ToListAsync();
        var doc = matches.FirstOrDefault(m => string.Equals(m.Path, normalized, StringComparison.Ordinal))
                  ?? matches.FirstOrDefault();

        if (doc != null && !string.IsNullOrWhiteSpace(doc.Message))
        {
            TVector<IMessageEntity>? entities = null;
            if (doc.EntitiesBytes is { Length: > 0 })
            {
                try
                {
                    var parsed = doc.EntitiesBytes.ToTObject<TVector<IMessageEntity>>();
                    if (parsed is { Count: > 0 })
                    {
                        entities = parsed;
                    }
                }
                catch
                {
                    entities = null;
                }
            }

            return new TDeepLinkInfo
            {
                UpdateApp = doc.UpdateApp,
                Message = doc.Message,
                Entities = entities
            };
        }

        // Built-in unsupported-link helper per https://corefork.telegram.org/api/links#unsupported-links.
        var brand = brandingOptions?.CurrentValue.BrandName;
        if (string.IsNullOrWhiteSpace(brand))
        {
            brand = "Telegram";
        }

        if (basePath.StartsWith("unsupported", StringComparison.Ordinal) ||
            basePath.StartsWith("update", StringComparison.Ordinal))
        {
            return new TDeepLinkInfo
            {
                UpdateApp = true,
                Message = $"Please update your {brand} app to the latest version to open this link."
            };
        }

        return new TDeepLinkInfoEmpty();
    }

    internal static string NormalizePath(string rawPath)
    {
        var path = rawPath.Trim();
        if (path.StartsWith("tg://", StringComparison.OrdinalIgnoreCase))
        {
            path = path[5..];
        }
        else if (path.StartsWith("tg:", StringComparison.OrdinalIgnoreCase))
        {
            path = path[3..];
        }

        return path.TrimStart('/').ToLowerInvariant();
    }
}
