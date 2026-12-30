using System.Text.Json;
using Google.Protobuf;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MyTelegram.GrpcService;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

[BsonIgnoreExtraElements]
internal sealed class AppUpdateDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;
    public int VersionCode { get; set; }
    public string Version { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? Url { get; set; }
    public bool CanNotSkip { get; set; }
    public bool Popup { get; set; }
    public byte[]? EntitiesBytes { get; set; }
    public bool Enabled { get; set; } = true;
    public long? DocumentId { get; set; }
    public long? DocumentAccessHash { get; set; }
    public int? DocumentDcId { get; set; }
    public long? DocumentSize { get; set; }
    public string? DocumentMimeType { get; set; }
    public string? DocumentFileName { get; set; }
}

/// <summary>
/// Returns information on update availability for the current application.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getAppUpdate"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetAppUpdateHandler(
    IMongoDatabase? mongoDatabase = null,
    IOptionsMonitor<HelpBrandingOptions>? brandingOptions = null,
    IStoredFileStorage? storedFileStorage = null,
    IFileReferenceHelper? fileReferenceHelper = null,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? serverOptions = null,
    ILogger<GetAppUpdateHandler>? logger = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetAppUpdate, MyTelegram.Schema.Help.IAppUpdate>
{
    public const string CollectionName = "app_updates";
    private const string DeviceReadModelCollection = "eventflow-devicereadmodel";
    private const string DefaultUpdateJsonPath = "/app/update.json";
    private static readonly SemaphoreSlim PublishLock = new(1, 1);
    private const int MediaDcId = 2;

    protected override async Task<MyTelegram.Schema.Help.IAppUpdate> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestGetAppUpdate obj)
    {
        var source = (obj.Source ?? string.Empty).Trim();
        var candidate = await TryLoadFromMongoAsync(source)
                        ?? TryLoadFromJsonFile(source);

        if (candidate == null || string.IsNullOrWhiteSpace(candidate.Version))
        {
            return new TNoAppUpdate();
        }

        // If the caller's device is already on this version or newer, report no update available.
        var currentVersion = await TryGetClientAppVersionAsync(input);
        if (!string.IsNullOrWhiteSpace(currentVersion)
            && CompareVersions(currentVersion, candidate.Version) >= 0)
        {
            return new TNoAppUpdate();
        }

        var currentVersionCode = await TryGetClientAppVersionCodeAsync(input);
        if (candidate.VersionCode > 0 && currentVersionCode >= candidate.VersionCode)
        {
            return new TNoAppUpdate();
        }

        candidate = await EnsureDocumentPublishedAsync(candidate);

        TVector<IMessageEntity> entities = [];
        if (candidate.EntitiesBytes is { Length: > 0 })
        {
            try
            {
                entities = candidate.EntitiesBytes.ToTObject<TVector<IMessageEntity>>() ?? [];
            }
            catch
            {
                entities = [];
            }
        }

        return new TAppUpdate
        {
            Id = candidate.VersionCode,
            Version = candidate.Version,
            Text = candidate.Text,
            Entities = entities,
            Document = CreateDocument(candidate),
            Url = candidate.DocumentId.HasValue || string.IsNullOrWhiteSpace(candidate.Url) ? null : candidate.Url,
            CanNotSkip = candidate.CanNotSkip || candidate.Popup
        };
    }

    private async Task<AppUpdateDocument> EnsureDocumentPublishedAsync(AppUpdateDocument candidate)
    {
        var path = brandingOptions?.CurrentValue.UpdateFilePath;
        if (candidate.DocumentId.HasValue || string.IsNullOrWhiteSpace(path) ||
            mongoDatabase == null || storedFileStorage == null || fileReferenceHelper == null ||
            serverOptions == null || !File.Exists(path))
        {
            return candidate;
        }

        await PublishLock.WaitAsync();
        try
        {
            var collection = mongoDatabase.GetCollection<AppUpdateDocument>(CollectionName);
            var fresh = await collection.Find(x => x.Id == candidate.Id).FirstOrDefaultAsync();
            if (fresh?.DocumentId is > 0)
            {
                return fresh;
            }

            var fileInfo = new FileInfo(path);
            if (fileInfo.Length is <= 0 or > int.MaxValue)
            {
                logger?.LogWarning("The app update file at {Path} has an unsupported size", path);
                return candidate;
            }

            var documentId = GenerateId();
            var accessHash = GenerateId();
            var fileReference = fileReferenceHelper.Create(AccessHashType.Document, documentId);
            var fileName = "testgram.apk";
            const string mimeType = "application/vnd.android.package-archive";

            try
            {
                await storedFileStorage.UploadFileAsync(documentId, path);
                var grpc = GrpcClientFactory.CreateMediaServiceClient(serverOptions.CurrentValue.FileServerGrpcServiceUrl);
                var response = await grpc.CreateDocumentAsync(new CreateDocumentRequest
                {
                    StickerId = documentId,
                    AccessHash = accessHash,
                    MimeType = mimeType,
                    Size = checked((int)fileInfo.Length),
                    ThumbSize = string.Empty,
                    Emoji = string.Empty,
                    IsAnimated = false,
                    Thumb = string.Empty,
                    VideoThumb = string.Empty,
                    FileReference = ByteString.CopyFrom(fileReference),
                    AttributeFileName = fileName,
                    StickerType = 0
                }).ResponseAsync;

                if (!response.Success)
                {
                    await storedFileStorage.DeleteObjectAsync(documentId);
                    logger?.LogWarning("The file server refused to register app update document {DocumentId}", documentId);
                    return candidate;
                }
            }
            catch
            {
                await storedFileStorage.DeleteObjectAsync(documentId);
                throw;
            }

            var mediaDcId = serverOptions.CurrentValue.DcOptions?
                                .FirstOrDefault(p => p.Id == MediaDcId && p.Enabled)?.Id
                            ?? serverOptions.CurrentValue.ThisDcId;

            await collection.UpdateOneAsync(
                x => x.Id == candidate.Id,
                Builders<AppUpdateDocument>.Update
                    .Set(x => x.DocumentId, documentId)
                    .Set(x => x.DocumentAccessHash, accessHash)
                    .Set(x => x.DocumentDcId, mediaDcId)
                    .Set(x => x.DocumentSize, fileInfo.Length)
                    .Set(x => x.DocumentMimeType, mimeType)
                    .Set(x => x.DocumentFileName, fileName));

            candidate.DocumentId = documentId;
            candidate.DocumentAccessHash = accessHash;
            candidate.DocumentDcId = mediaDcId;
            candidate.DocumentSize = fileInfo.Length;
            candidate.DocumentMimeType = mimeType;
            candidate.DocumentFileName = fileName;
            return candidate;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not publish the app update as a Telegram document; the configured URL remains available");
            return candidate;
        }
        finally
        {
            PublishLock.Release();
        }
    }

    private MyTelegram.Schema.IDocument? CreateDocument(AppUpdateDocument candidate)
    {
        if (candidate.DocumentId is not > 0 || candidate.DocumentAccessHash is not > 0 ||
            candidate.DocumentSize is not > 0 || fileReferenceHelper == null)
        {
            return null;
        }

        return new MyTelegram.Schema.TDocument
        {
            Id = candidate.DocumentId.Value,
            AccessHash = candidate.DocumentAccessHash.Value,
            FileReference = fileReferenceHelper.Create(AccessHashType.Document, candidate.DocumentId.Value),
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            MimeType = candidate.DocumentMimeType ?? "application/vnd.android.package-archive",
            Size = candidate.DocumentSize.Value,
            DcId = candidate.DocumentDcId.GetValueOrDefault(1),
            Attributes = [new MyTelegram.Schema.TDocumentAttributeFilename
            {
                FileName = candidate.DocumentFileName ?? "testgram.apk"
            }]
        };
    }

    private static long GenerateId()
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var value = BitConverter.ToInt64(bytes) & long.MaxValue;
        return value == 0 ? 1 : value;
    }

    private async Task<AppUpdateDocument?> TryLoadFromMongoAsync(string source)
    {
        if (mongoDatabase == null)
        {
            return null;
        }

        var collection = mongoDatabase.GetCollection<AppUpdateDocument>(CollectionName);
        var f = Builders<AppUpdateDocument>.Filter;

        var sources = new List<string> { string.Empty, "*" };
        if (!string.IsNullOrEmpty(source))
        {
            sources.Add(source);
            var lower = source.ToLowerInvariant();
            if (!string.Equals(lower, source, StringComparison.Ordinal))
            {
                sources.Add(lower);
            }
        }

        var filter = f.And(
            f.In(x => x.Source, sources),
            f.Ne(x => x.Enabled, false));

        var candidates = await collection.Find(filter)
            .SortByDescending(x => x.VersionCode)
            .ToListAsync();

        if (candidates.Count == 0)
        {
            return null;
        }

        // Prefer an exact source match over wildcard/default entries.
        if (!string.IsNullOrEmpty(source))
        {
            var exact = candidates.FirstOrDefault(c => string.Equals(c.Source, source, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }
        }

        return candidates[0];
    }

    private AppUpdateDocument? TryLoadFromJsonFile(string source)
    {
        var path = brandingOptions?.CurrentValue.UpdateJsonPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = DefaultUpdateJsonPath;
        }

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                AppUpdateDocument? fallback = null;
                foreach (var entry in root.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var parsed = ParseJsonEntry(entry);
                    if (parsed == null || !parsed.Enabled)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(source)
                        && string.Equals(parsed.Source, source, StringComparison.OrdinalIgnoreCase))
                    {
                        return parsed;
                    }

                    if (string.IsNullOrEmpty(parsed.Source) || parsed.Source == "*")
                    {
                        fallback ??= parsed;
                    }
                }

                return fallback;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                // Support { "sources": { "<source>": { ... }, "default": { ... } } }
                if (root.TryGetProperty("sources", out var sourcesObj) && sourcesObj.ValueKind == JsonValueKind.Object)
                {
                    if (!string.IsNullOrEmpty(source) && TryGetPropertyIgnoreCase(sourcesObj, source, out var srcEntry))
                    {
                        return ParseJsonEntry(srcEntry);
                    }

                    if (TryGetPropertyIgnoreCase(sourcesObj, "default", out var defaultEntry)
                        || TryGetPropertyIgnoreCase(sourcesObj, "*", out defaultEntry))
                    {
                        return ParseJsonEntry(defaultEntry);
                    }
                }

                var direct = ParseJsonEntry(root);
                if (direct == null || !direct.Enabled)
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(direct.Source) && direct.Source != "*"
                    && !string.Equals(direct.Source, source, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return direct;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        return null;
    }

    private static AppUpdateDocument? ParseJsonEntry(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var version = GetString(el, "version");
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        return new AppUpdateDocument
        {
            Source = GetString(el, "source") ?? string.Empty,
            VersionCode = GetInt(el, "version_code") ?? GetInt(el, "id") ?? 0,
            Version = version,
            Text = GetString(el, "changelog") ?? GetString(el, "text") ?? string.Empty,
            Url = GetString(el, "file_url") ?? GetString(el, "url"),
            CanNotSkip = GetBool(el, "can_not_skip") || GetBool(el, "cannot_skip"),
            Popup = GetBool(el, "popup"),
            Enabled = !el.TryGetProperty("enabled", out var enProp) || enProp.ValueKind != JsonValueKind.False
        };
    }

    private async Task<string?> TryGetClientAppVersionAsync(IRequestInput input)
    {
        if (mongoDatabase == null || input.PermAuthKeyId == 0)
        {
            return null;
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(DeviceReadModelCollection);
        var filter = Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", input.PermAuthKeyId);
        var doc = await collection.Find(filter).FirstOrDefaultAsync();
        if (doc != null && doc.Contains("AppVersion") && doc["AppVersion"].IsString)
        {
            var appVersion = doc["AppVersion"].AsString;
            return appVersion;
        }

        return null;
    }

    private async Task<int> TryGetClientAppVersionCodeAsync(IRequestInput input)
    {
        if (mongoDatabase == null || input.PermAuthKeyId == 0)
        {
            return 0;
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(DeviceReadModelCollection);
        var filter = Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", input.PermAuthKeyId);
        var doc = await collection.Find(filter).FirstOrDefaultAsync();
        if (doc == null || !doc.TryGetValue("AppVersion", out var value) || !value.IsString)
        {
            return 0;
        }

        var appVersion = value.AsString;
        var versionCodeStart = appVersion.LastIndexOf('(');
        var versionCodeEnd = appVersion.LastIndexOf(')');
        return versionCodeStart >= 0 && versionCodeEnd > versionCodeStart + 1 &&
               int.TryParse(appVersion.AsSpan(versionCodeStart + 1, versionCodeEnd - versionCodeStart - 1), out var versionCode)
            ? versionCode
            : 0;
    }

    internal static int CompareVersions(string left, string right)
    {
        var leftParts = ParseVersionParts(left);
        var rightParts = ParseVersionParts(right);
        var len = Math.Max(leftParts.Length, rightParts.Length);
        for (var i = 0; i < len; i++)
        {
            var l = i < leftParts.Length ? leftParts[i] : 0;
            var r = i < rightParts.Length ? rightParts[i] : 0;
            if (l != r)
            {
                return l.CompareTo(r);
            }
        }

        return 0;
    }

    private static int[] ParseVersionParts(string version)
    {
        var cleaned = version.Trim().TrimStart('v', 'V');
        var dashIdx = cleaned.IndexOfAny(['-', '+', ' ']);
        if (dashIdx >= 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        var segments = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var parts = new int[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            int.TryParse(segments[i], out parts[i]);
        }

        return parts;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static bool GetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;
}
