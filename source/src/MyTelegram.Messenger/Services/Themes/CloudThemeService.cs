using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.WallPapers;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.Themes;

/// <inheritdoc />
public sealed class CloudThemeService(
    IMongoDatabase database,
    IWallPaperCatalog wallPaperCatalog,
    IFileReferenceHelper fileReferenceHelper,
    IAccessHashHelper2 accessHashHelper,
    IObjectMessageSender objectMessageSender,
    ILogger<CloudThemeService> logger) : ICloudThemeService, ITransientDependency
{
    private const string ThemesCollection = "themes";
    private const string ChatThemesCollection = "chat_themes";
    private const string UserThemesCollection = "user_themes";
    private const string InstalledThemesCollection = "user_installed_themes";
    private const string ThemeUploadsCollection = "theme_uploads";
    private const string DocumentsCollection = "eventflow-documentreadmodel";
    private const string CountersCollection = "counters";
    private const string ThemeIdCounter = "theme_id";

    private IMongoCollection<BsonDocument> Themes => database.GetCollection<BsonDocument>(ThemesCollection);
    private IMongoCollection<BsonDocument> ChatThemes => database.GetCollection<BsonDocument>(ChatThemesCollection);
    private IMongoCollection<BsonDocument> UserThemes => database.GetCollection<BsonDocument>(UserThemesCollection);
    private IMongoCollection<BsonDocument> InstalledThemes => database.GetCollection<BsonDocument>(InstalledThemesCollection);
    private IMongoCollection<BsonDocument> ThemeUploads => database.GetCollection<BsonDocument>(ThemeUploadsCollection);
    private IMongoCollection<BsonDocument> Documents => database.GetCollection<BsonDocument>(DocumentsCollection);

    public async Task RecordUploadedDocumentAsync(long userId, MyTelegram.Schema.TDocument document, string format)
    {
        var fileName = document.Attributes?.OfType<MyTelegram.Schema.TDocumentAttributeFilename>()
            .FirstOrDefault()?.FileName ?? string.Empty;

        var thumbsArray = new BsonArray();
        if (document.Thumbs != null)
        {
            foreach (var thumb in document.Thumbs)
            {
                if (thumb is MyTelegram.Schema.TPhotoSize ps)
                {
                    thumbsArray.Add(new BsonDocument
                    {
                        ["Type"] = ps.Type,
                        ["W"] = ps.W,
                        ["H"] = ps.H,
                        ["Size"] = ps.Size
                    });
                }
                else if (thumb is MyTelegram.Schema.TPhotoStrippedSize stripped)
                {
                    thumbsArray.Add(new BsonDocument
                    {
                        ["Type"] = stripped.Type,
                        ["Bytes"] = new BsonBinaryData(stripped.Bytes.ToArray())
                    });
                }
            }
        }

        var uploadDoc = new BsonDocument
        {
            ["_id"] = $"theme-upload-{document.Id}",
            ["DocumentId"] = document.Id,
            ["AccessHash"] = document.AccessHash,
            ["UserId"] = userId,
            ["Format"] = format,
            ["MimeType"] = document.MimeType,
            ["FileName"] = fileName,
            ["Size"] = document.Size,
            ["Date"] = document.Date,
            ["DcId"] = document.DcId > 0 ? document.DcId : MyTelegramConsts.MediaDcId,
            ["UploadedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        if (thumbsArray.Count > 0)
        {
            uploadDoc["Thumbs"] = thumbsArray;
        }

        await ThemeUploads.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", $"theme-upload-{document.Id}"),
            uploadDoc,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<MyTelegram.Schema.ITheme> CreateThemeAsync(
        IRequestInput input,
        string slug,
        string title,
        MyTelegram.Schema.IInputDocument? document,
        TVector<MyTelegram.Schema.IInputThemeSettings>? settings)
    {
        var userId = input.UserId;
        var validatedTitle = ThemeFormatHelper.ValidateTitleOrThrow(title);

        // Validate user-supplied slug BEFORE checking document so tdesktop's dry-run pre-check
        // (createTheme with InputDocumentEmpty) surfaces THEME_TITLE_INVALID / THEME_SLUG_INVALID /
        // THEME_SLUG_OCCUPIED first, and THEME_FILE_INVALID when title & slug are acceptable.
        string finalSlug;
        if (!string.IsNullOrWhiteSpace(slug))
        {
            finalSlug = ThemeFormatHelper.ValidateSlugOrThrow(slug);
            var existing = await Themes.Find(Builders<BsonDocument>.Filter.Eq("Slug", finalSlug))
                .FirstOrDefaultAsync();
            if (existing != null)
            {
                ThemeExtraRpcErrors.ThemeSlugOccupied.ThrowRpcError();
            }
        }
        else
        {
            finalSlug = await GenerateUniqueSlugAsync();
        }

        // Validate document if present (including tdesktop's TInputDocumentEmpty pre-check).
        ValidatedThemeDocument? validatedDoc = null;
        if (document != null)
        {
            validatedDoc = await ValidateThemeDocumentAsync(input, document, requiredFormat: null);
        }

        var hasSettings = settings is { Count: > 0 };
        if (validatedDoc == null && !hasSettings)
        {
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
        }

        var serializedSettings = await ThemeSettingsSerializer.SerializeAsync(input, accessHashHelper, wallPaperCatalog, settings);

        var themeId = await NextThemeIdAsync();
        var accessHash = NewAccessHash();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var documentsMap = new BsonDocument();
        if (validatedDoc != null)
        {
            documentsMap[validatedDoc.Format] = validatedDoc.DocumentId;
        }

        var themeDoc = new BsonDocument
        {
            ["_id"] = $"theme-{themeId}",
            ["ThemeId"] = themeId,
            ["AccessHash"] = accessHash,
            ["Slug"] = finalSlug,
            ["Title"] = validatedTitle,
            ["CreatorUserId"] = userId,
            ["IsDefault"] = false,
            ["Listed"] = false,
            ["ForChat"] = false,
            ["Documents"] = documentsMap,
            ["InstallsCount"] = 0,
            ["CreatedAt"] = now,
            ["UpdatedAt"] = now
        };

        if (validatedDoc != null)
        {
            themeDoc["DocumentId"] = validatedDoc.DocumentId;
        }

        if (serializedSettings.Count > 0)
        {
            themeDoc["Settings"] = serializedSettings;
        }

        await Themes.InsertOneAsync(themeDoc);
        await UpsertUserThemeEntryAsync(userId, themeId, removed: false);

        logger.LogInformation(
            "Theme created: ThemeId={ThemeId}, Slug={Slug}, Format={Format}, UserId={UserId}",
            themeId, finalSlug, validatedDoc?.Format ?? "settings-only", userId);

        var built = await BuildThemeAsync(themeDoc, userId, validatedDoc?.Format);
        return built;
    }

    public async Task<MyTelegram.Schema.ITheme> UpdateThemeAsync(
        IRequestInput input,
        string format,
        MyTelegram.Schema.IInputTheme inputTheme,
        string? slug,
        string? title,
        MyTelegram.Schema.IInputDocument? document,
        TVector<MyTelegram.Schema.IInputThemeSettings>? settings)
    {
        var userId = input.UserId;
        var normalizedFormat = ThemeFormatHelper.NormalizeFormatOrThrow(format);
        var themeDoc = await ResolveCloudThemeOrThrowAsync(input, inputTheme, slugNotFoundIsSlugInvalid: false);

        var themeId = GetInt64(themeDoc, "ThemeId");
        var creatorUserId = GetInt64(themeDoc, "CreatorUserId");
        if (creatorUserId != userId)
        {
            RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
        }

        var updateBuilder = Builders<BsonDocument>.Update;
        var updates = new List<UpdateDefinition<BsonDocument>>();

        if (slug != null)
        {
            var validatedSlug = ThemeFormatHelper.ValidateSlugOrThrow(slug);
            var conflict = await Themes.Find(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("Slug", validatedSlug),
                    Builders<BsonDocument>.Filter.Ne("ThemeId", themeId)))
                .FirstOrDefaultAsync();
            if (conflict != null)
            {
                ThemeExtraRpcErrors.ThemeSlugOccupied.ThrowRpcError();
            }

            updates.Add(updateBuilder.Set("Slug", validatedSlug));
        }

        if (title != null)
        {
            var validatedTitle = ThemeFormatHelper.ValidateTitleOrThrow(title);
            updates.Add(updateBuilder.Set("Title", validatedTitle));
        }

        if (document != null)
        {
            var validatedDoc = await ValidateThemeDocumentAsync(input, document, requiredFormat: normalizedFormat);
            updates.Add(updateBuilder.Set($"Documents.{normalizedFormat}", validatedDoc.DocumentId));
            updates.Add(updateBuilder.Set("DocumentId", validatedDoc.DocumentId));
        }

        if (settings != null)
        {
            var serializedSettings = await ThemeSettingsSerializer.SerializeAsync(input, accessHashHelper, wallPaperCatalog, settings);
            if (serializedSettings.Count > 0)
            {
                updates.Add(updateBuilder.Set("Settings", serializedSettings));
            }
            else
            {
                updates.Add(updateBuilder.Unset("Settings"));
            }
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        updates.Add(updateBuilder.Set("UpdatedAt", now));

        var filter = Builders<BsonDocument>.Filter.Eq("ThemeId", themeId);
        await Themes.UpdateOneAsync(filter, updateBuilder.Combine(updates));

        var reloaded = await Themes.Find(filter).FirstOrDefaultAsync() ?? themeDoc;

        logger.LogInformation(
            "Theme updated: ThemeId={ThemeId}, Format={Format}, UserId={UserId}",
            themeId, normalizedFormat, userId);

        await BroadcastThemeUpdateAsync(reloaded, creatorUserId, input.PermAuthKeyId, normalizedFormat);

        return await BuildThemeAsync(reloaded, userId, normalizedFormat);
    }

    public async Task<MyTelegram.Schema.ITheme> GetThemeAsync(
        IRequestInput input,
        string format,
        MyTelegram.Schema.IInputTheme inputTheme)
    {
        var normalizedFormat = ThemeFormatHelper.NormalizeFormatOrThrow(format);

        // Search cloud themes first; fall back to chat_themes (read-only) so clients reloading
        // an applied chat theme via account.getTheme succeed.
        var themeDoc = await TryFindThemeAsync(input, Themes, inputTheme);
        if (themeDoc == null)
        {
            themeDoc = await TryFindThemeAsync(input, ChatThemes, inputTheme);
        }

        if (themeDoc == null)
        {
            if (inputTheme is MyTelegram.Schema.TInputThemeSlug)
            {
                RpcErrors.RpcErrors400.ThemeSlugInvalid.ThrowRpcError();
            }
            else
            {
                RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
            }
        }

        return await BuildThemeAsync(themeDoc!, input.UserId, normalizedFormat);
    }

    public async Task<ThemeWebPageData?> GetThemeForWebPageAsync(
        string slug,
        long selfUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var trimmed = slug.Trim();
        var filter = Builders<BsonDocument>.Filter.Eq("Slug", trimmed);
        var themeDoc = await Themes.Find(filter).FirstOrDefaultAsync(cancellationToken)
                       ?? await ChatThemes.Find(filter).FirstOrDefaultAsync(cancellationToken);
        if (themeDoc == null)
        {
            return null;
        }

        // Collect ALL uploaded platform documents (android, ios, tdesktop, macos) because
        // Android scans webPageAttributeTheme.documents for application/x-tgtheme-android
        // while tdesktop scans it for application/x-tgtheme-tdesktop.
        var docIds = new HashSet<long>();
        if (themeDoc.Contains("Documents") && themeDoc["Documents"].IsBsonDocument)
        {
            foreach (var element in themeDoc["Documents"].AsBsonDocument.Elements)
            {
                var id = element.Value.IsNumeric ? element.Value.ToInt64() : 0L;
                if (id > 0)
                {
                    docIds.Add(id);
                }
            }
        }

        var legacyDocId = GetInt64(themeDoc, "DocumentId");
        if (legacyDocId > 0)
        {
            docIds.Add(legacyDocId);
        }

        var documentsById = await LoadDocumentsByIdAsync(docIds);
        var documents = docIds
            .Where(documentsById.ContainsKey)
            .Select(id => (MyTelegram.Schema.IDocument)documentsById[id])
            .ToList();

        var forChat = GetBool(themeDoc, "ForChat");
        var emoticon = GetString(themeDoc, "Emoticon");
        var settingsArray = themeDoc.Contains("Settings") && themeDoc["Settings"].IsBsonArray
            ? themeDoc["Settings"].AsBsonArray
            : null;
        var settingsList = await ThemeSettingsSerializer.DeserializeAsync(
            wallPaperCatalog,
            settingsArray,
            selfUserId,
            fallbackEmoticon: forChat ? emoticon : null);

        var title = GetString(themeDoc, "Title");
        if (string.IsNullOrWhiteSpace(title))
        {
            title = trimmed;
        }

        return new ThemeWebPageData(
            Title: title,
            Slug: GetString(themeDoc, "Slug") ?? trimmed,
            Documents: documents,
            Settings: settingsList?.FirstOrDefault());
    }

    public async Task<MyTelegram.Schema.Account.IThemes> GetThemesAsync(
        long userId,
        string format,
        long hash)
    {
        var normalizedFormat = ThemeFormatHelper.NormalizeFormatOrThrow(format);

        var userRows = await UserThemes
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .ToListAsync();

        var orderedSavedIds = new List<long>();
        var knownIds = new HashSet<long>();

        foreach (var row in userRows.OrderByDescending(r =>
                     GetInt64(r, "Order", GetInt64(r, "SavedAt", GetInt64(r, "InstalledAt")))))
        {
            var themeId = GetInt64(row, "ThemeId");
            if (themeId == 0 || !knownIds.Add(themeId))
            {
                continue;
            }

            if (GetBool(row, "Removed"))
            {
                continue;
            }

            orderedSavedIds.Add(themeId);
        }

        var orderedDocs = new List<BsonDocument>();

        if (orderedSavedIds.Count > 0)
        {
            var savedDocs = await Themes
                .Find(Builders<BsonDocument>.Filter.In("ThemeId", orderedSavedIds))
                .ToListAsync();
            var byId = savedDocs.ToDictionary(d => GetInt64(d, "ThemeId"));

            foreach (var themeId in orderedSavedIds)
            {
                if (byId.TryGetValue(themeId, out var doc))
                {
                    orderedDocs.Add(doc);
                }
            }
        }

        // Append default / listed themes that the user has neither explicitly saved nor tombstoned.
        // Never query Filter.Empty — private themes created by other accounts must never leak.
        var defaultFilter = Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("Listed", true),
            Builders<BsonDocument>.Filter.Eq("IsDefault", true));
        var defaultDocs = await Themes.Find(defaultFilter).ToListAsync();
        foreach (var doc in defaultDocs
                     .OrderBy(d => GetInt32(d, "Order") ?? 0)
                     .ThenBy(d => GetInt64(d, "ThemeId")))
        {
            var themeId = GetInt64(doc, "ThemeId");
            if (themeId != 0 && !knownIds.Contains(themeId))
            {
                orderedDocs.Add(doc);
            }
        }

        var themes = await BuildThemesBatchAsync(orderedDocs, userId, normalizedFormat);
        var computedHash = ComputeListHash(themes);

        if (hash != 0 && computedHash != 0 && hash == computedHash)
        {
            return new MyTelegram.Schema.Account.TThemesNotModified();
        }

        return new MyTelegram.Schema.Account.TThemes
        {
            Hash = computedHash,
            Themes = themes
        };
    }

    public async Task<bool> SaveThemeAsync(IRequestInput input, MyTelegram.Schema.IInputTheme inputTheme, bool unsave)
    {
        var userId = input.UserId;
        var themeDoc = await ResolveCloudThemeOrThrowAsync(input, inputTheme, slugNotFoundIsSlugInvalid: false);
        var themeId = GetInt64(themeDoc, "ThemeId");
        var isListed = GetBool(themeDoc, "Listed") || GetBool(themeDoc, "IsDefault");

        if (unsave)
        {
            if (isListed)
            {
                await UpsertUserThemeEntryAsync(userId, themeId, removed: true);
            }
            else
            {
                await DeleteUserThemeEntryAsync(userId, themeId);
            }
        }
        else
        {
            await UpsertUserThemeEntryAsync(userId, themeId, removed: false);
        }

        return true;
    }

    public async Task<bool> InstallThemeAsync(
        IRequestInput input,
        bool dark,
        MyTelegram.Schema.IInputTheme? inputTheme,
        string? format,
        MyTelegram.Schema.IBaseTheme? baseTheme)
    {
        var userId = input.UserId;
        string? normalizedFormat = null;
        if (!string.IsNullOrWhiteSpace(format))
        {
            normalizedFormat = ThemeFormatHelper.NormalizeFormatOrThrow(format);
        }

        long? newThemeId = null;
        if (inputTheme != null)
        {
            var themeDoc = await ResolveCloudThemeOrThrowAsync(input, inputTheme, slugNotFoundIsSlugInvalid: false);
            newThemeId = GetInt64(themeDoc, "ThemeId");
        }

        var slotKey = InstalledSlotKey(userId, dark);
        var slotFilter = Builders<BsonDocument>.Filter.Eq("_id", slotKey);
        var previousSlot = await InstalledThemes.Find(slotFilter).FirstOrDefaultAsync();
        long? previousThemeId = previousSlot != null && previousSlot.Contains("ThemeId") && !previousSlot["ThemeId"].IsBsonNull
            ? previousSlot["ThemeId"].ToInt64()
            : null;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var slotDoc = new BsonDocument
        {
            ["_id"] = slotKey,
            ["UserId"] = userId,
            ["Dark"] = dark,
            ["ThemeId"] = newThemeId.HasValue ? (BsonValue)newThemeId.Value : BsonNull.Value,
            ["Format"] = normalizedFormat != null ? (BsonValue)normalizedFormat : BsonNull.Value,
            ["BaseTheme"] = baseTheme != null ? (BsonValue)ThemeFormatHelper.BaseThemeToName(baseTheme) : BsonNull.Value,
            ["UpdatedAt"] = now
        };

        await InstalledThemes.ReplaceOneAsync(slotFilter, slotDoc, new ReplaceOptions { IsUpsert = true });

        if (newThemeId.HasValue)
        {
            // Keep the installed cloud theme in the user's saved list (if not already present).
            var existingSaved = await FindUserThemeEntryAsync(userId, newThemeId.Value);
            if (existingSaved == null || GetBool(existingSaved, "Removed"))
            {
                await UpsertUserThemeEntryAsync(userId, newThemeId.Value, removed: false);
            }
        }

        if (previousThemeId.HasValue && previousThemeId != newThemeId)
        {
            await RefreshInstallsCountAsync(previousThemeId.Value);
        }

        if (newThemeId.HasValue)
        {
            await RefreshInstallsCountAsync(newThemeId.Value);
        }

        return true;
    }

    private async Task BroadcastThemeUpdateAsync(
        BsonDocument themeDoc,
        long creatorUserId,
        long? excludePermAuthKeyId,
        string updatedFormat)
    {
        var themeId = GetInt64(themeDoc, "ThemeId");

        // Collect all users who have installed this theme, together with their preferred format.
        var recipientFormats = new Dictionary<long, string>();
        var installedRows = await InstalledThemes
            .Find(Builders<BsonDocument>.Filter.Eq("ThemeId", themeId))
            .ToListAsync();

        foreach (var row in installedRows)
        {
            var recipientId = GetInt64(row, "UserId");
            if (recipientId == 0)
            {
                continue;
            }

            var fmt = GetString(row, "Format");
            if (!recipientFormats.ContainsKey(recipientId) || !string.IsNullOrEmpty(fmt))
            {
                recipientFormats[recipientId] = !string.IsNullOrEmpty(fmt) ? fmt : updatedFormat;
            }
        }

        // Creator's other sessions also receive updateTheme.
        recipientFormats.TryAdd(creatorUserId, updatedFormat);

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (recipientId, recipientFormat) in recipientFormats)
        {
            try
            {
                var themeForRecipient = await BuildThemeAsync(themeDoc, recipientId, recipientFormat);
                var updates = new MyTelegram.Schema.TUpdates
                {
                    Updates = new TVector<MyTelegram.Schema.IUpdate>(new MyTelegram.Schema.TUpdateTheme
                    {
                        Theme = themeForRecipient
                    }),
                    Users = new TVector<MyTelegram.Schema.IUser>(),
                    Chats = new TVector<MyTelegram.Schema.IChat>(),
                    Date = now,
                    Seq = 0
                };

                await objectMessageSender.PushMessageToPeerAsync(
                    new Peer(PeerType.User, recipientId),
                    updates,
                    excludeAuthKeyId: recipientId == creatorUserId ? excludePermAuthKeyId : null);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to push updateTheme for ThemeId={ThemeId} to UserId={UserId}",
                    themeId, recipientId);
            }
        }
    }

    private async Task<ValidatedThemeDocument> ValidateThemeDocumentAsync(
        IRequestInput input,
        MyTelegram.Schema.IInputDocument inputDocument,
        string? requiredFormat)
    {
        if (inputDocument is not MyTelegram.Schema.TInputDocument inputDoc || inputDoc.Id == 0)
        {
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
            return null!;
        }

        // TDocument.AccessHash is rewritten per session on the way out by AccessHashHelper2,
        // so clients quote back the session-bound HMAC hash rather than the raw DB column.
        if (!await accessHashHelper.IsAccessHashValidAsync(input, inputDoc.Id, inputDoc.AccessHash, AccessHashType.Document))
        {
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
        }

        var docRow = await Documents
            .Find(Builders<BsonDocument>.Filter.Eq("DocumentId", inputDoc.Id))
            .FirstOrDefaultAsync();
        var uploadRow = await ThemeUploads
            .Find(Builders<BsonDocument>.Filter.Eq("DocumentId", inputDoc.Id))
            .FirstOrDefaultAsync();

        if (docRow == null && uploadRow == null)
        {
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
        }

        if (uploadRow != null)
        {
            var uploaderId = GetInt64(uploadRow, "UserId");
            if (uploaderId != 0 && uploaderId != input.UserId)
            {
                RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
            }
        }

        var mimeType = GetString(uploadRow, "MimeType") ?? GetString(docRow, "MimeType");
        var docFormat = ThemeFormatHelper.ExtractFormatFromMimeOrThrow(mimeType);

        if (requiredFormat != null && !string.Equals(docFormat, requiredFormat, StringComparison.OrdinalIgnoreCase))
        {
            RpcErrors.RpcErrors400.ThemeMimeInvalid.ThrowRpcError();
        }

        return new ValidatedThemeDocument(inputDoc.Id, docFormat);
    }

    private async Task<BsonDocument> ResolveCloudThemeOrThrowAsync(
        IRequestInput input,
        MyTelegram.Schema.IInputTheme inputTheme,
        bool slugNotFoundIsSlugInvalid)
    {
        var doc = await TryFindThemeAsync(input, Themes, inputTheme);
        if (doc == null)
        {
            if (slugNotFoundIsSlugInvalid && inputTheme is MyTelegram.Schema.TInputThemeSlug)
            {
                RpcErrors.RpcErrors400.ThemeSlugInvalid.ThrowRpcError();
            }
            else
            {
                RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
            }
        }

        return doc!;
    }

    private async Task<BsonDocument?> TryFindThemeAsync(
        IRequestInput input,
        IMongoCollection<BsonDocument> collection,
        MyTelegram.Schema.IInputTheme inputTheme)
    {
        switch (inputTheme)
        {
            case MyTelegram.Schema.TInputTheme byId:
            {
                if (byId.Id == 0)
                {
                    return null;
                }

                if (!await accessHashHelper.IsAccessHashValidAsync(input, byId.Id, byId.AccessHash, AccessHashType.Theme))
                {
                    return null;
                }

                return await collection
                    .Find(Builders<BsonDocument>.Filter.Eq("ThemeId", byId.Id))
                    .FirstOrDefaultAsync();
            }
            case MyTelegram.Schema.TInputThemeSlug bySlug:
            {
                if (string.IsNullOrWhiteSpace(bySlug.Slug))
                {
                    return null;
                }

                return await collection
                    .Find(Builders<BsonDocument>.Filter.Eq("Slug", bySlug.Slug.Trim()))
                    .FirstOrDefaultAsync();
            }
            default:
                return null;
        }
    }

    private async Task<MyTelegram.Schema.TTheme> BuildThemeAsync(
        BsonDocument themeDoc,
        long selfUserId,
        string? format)
    {
        var batch = await BuildThemesBatchAsync([themeDoc], selfUserId, format);
        return (MyTelegram.Schema.TTheme)batch[0];
    }

    private async Task<TVector<MyTelegram.Schema.ITheme>> BuildThemesBatchAsync(
        IReadOnlyList<BsonDocument> themeDocs,
        long selfUserId,
        string? format)
    {
        var result = new TVector<MyTelegram.Schema.ITheme>();
        if (themeDocs.Count == 0)
        {
            return result;
        }

        var docIds = new HashSet<long>();
        foreach (var themeDoc in themeDocs)
        {
            var docId = ResolveDocumentIdForFormat(themeDoc, format);
            if (docId > 0)
            {
                docIds.Add(docId);
            }
        }

        var documentsById = await LoadDocumentsByIdAsync(docIds);

        foreach (var doc in themeDocs)
        {
            var themeId = GetInt64(doc, "ThemeId");
            var creatorUserId = GetInt64(doc, "CreatorUserId");
            var isDefault = GetBool(doc, "IsDefault") || GetBool(doc, "Default");
            var forChat = GetBool(doc, "ForChat");
            var emoticon = GetString(doc, "Emoticon");

            MyTelegram.Schema.IDocument? themeDocument = null;
            var docId = ResolveDocumentIdForFormat(doc, format);
            if (docId > 0 && documentsById.TryGetValue(docId, out var loadedDoc))
            {
                // For legacy single-DocumentId rows without a Documents map, only attach if MIME matches format.
                if (string.IsNullOrEmpty(format) ||
                    HasExplicitFormatMapping(doc, format) ||
                    (ThemeFormatHelper.TryExtractFormatFromMime(loadedDoc.MimeType, out var loadedFormat) &&
                     string.Equals(loadedFormat, format, StringComparison.OrdinalIgnoreCase)))
                {
                    themeDocument = loadedDoc;
                }
            }

            var settingsArray = doc.Contains("Settings") && doc["Settings"].IsBsonArray
                ? doc["Settings"].AsBsonArray
                : null;
            var settings = await ThemeSettingsSerializer.DeserializeAsync(
                wallPaperCatalog,
                settingsArray,
                selfUserId,
                fallbackEmoticon: forChat ? emoticon : null);

            var theme = new MyTelegram.Schema.TTheme
            {
                Creator = creatorUserId != 0 && creatorUserId == selfUserId,
                Default = isDefault,
                ForChat = forChat,
                Id = themeId,
                AccessHash = GetInt64(doc, "AccessHash"),
                Slug = GetString(doc, "Slug") ?? string.Empty,
                Title = GetString(doc, "Title") ?? string.Empty,
                Document = themeDocument,
                Settings = settings,
                Emoticon = string.IsNullOrEmpty(emoticon) ? null : emoticon,
                InstallsCount = forChat ? null : GetInt32(doc, "InstallsCount") ?? 0
            };

            result.Add(theme);
        }

        return result;
    }

    private async Task<Dictionary<long, MyTelegram.Schema.TDocument>> LoadDocumentsByIdAsync(
        HashSet<long> documentIds)
    {
        var map = new Dictionary<long, MyTelegram.Schema.TDocument>();
        if (documentIds.Count == 0)
        {
            return map;
        }

        var docs = await Documents
            .Find(Builders<BsonDocument>.Filter.In("DocumentId", documentIds))
            .ToListAsync();
        var uploads = await ThemeUploads
            .Find(Builders<BsonDocument>.Filter.In("DocumentId", documentIds))
            .ToListAsync();
        var uploadById = uploads.ToDictionary(d => GetInt64(d, "DocumentId"));

        foreach (var doc in docs)
        {
            var documentId = GetInt64(doc, "DocumentId");
            if (documentId == 0)
            {
                continue;
            }

            uploadById.TryGetValue(documentId, out var upload);
            map[documentId] = BuildDocument(doc, upload);
        }

        return map;
    }

    private MyTelegram.Schema.TDocument BuildDocument(BsonDocument doc, BsonDocument? upload)
    {
        var documentId = GetInt64(doc, "DocumentId");
        var mimeType = GetString(upload, "MimeType") ?? GetString(doc, "MimeType") ?? "application/octet-stream";
        var dcId = GetInt32(doc, "DcId");
        if (dcId is not > 0)
        {
            dcId = GetInt32(upload, "DcId");
        }

        var attributes = ExtractAttributes(doc, upload);
        var thumbs = ExtractThumbs(doc);
        if (thumbs.Count == 0 && upload != null)
        {
            thumbs = ExtractThumbs(upload);
        }
        var videoThumbs = ExtractVideoThumbs(doc);

        return new MyTelegram.Schema.TDocument
        {
            Id = documentId,
            AccessHash = GetInt64(doc, "AccessHash"),
            FileReference = fileReferenceHelper.Create(AccessHashType.Document, documentId),
            Date = GetInt32(doc, "Date") ?? 0,
            MimeType = mimeType,
            Size = GetInt64(doc, "Size"),
            Thumbs = thumbs,
            VideoThumbs = videoThumbs,
            DcId = dcId is > 0 ? dcId.Value : MyTelegramConsts.MediaDcId,
            Attributes = attributes
        };
    }

    private static TVector<MyTelegram.Schema.IDocumentAttribute> ExtractAttributes(
        BsonDocument doc,
        BsonDocument? upload)
    {
        TVector<MyTelegram.Schema.IDocumentAttribute>? attributes = null;

        if (doc.Contains("Attributes") && doc["Attributes"].BsonType == BsonType.Binary)
        {
            try
            {
                var bytes = doc["Attributes"].AsBsonBinaryData.Bytes;
                if (bytes.Length > 0)
                {
                    attributes = bytes.ToTObject<TVector<MyTelegram.Schema.IDocumentAttribute>>();
                }
            }
            catch
            {
                attributes = null;
            }
        }

        attributes ??= new TVector<MyTelegram.Schema.IDocumentAttribute>();

        if (!attributes.OfType<MyTelegram.Schema.TDocumentAttributeFilename>().Any())
        {
            var fileName = GetString(upload, "FileName")
                           ?? GetString(doc, "Name")
                           ?? GetString(doc, "FileName");
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                attributes.Add(new MyTelegram.Schema.TDocumentAttributeFilename
                {
                    FileName = fileName
                });
            }
        }

        return attributes;
    }

    private static TVector<MyTelegram.Schema.IPhotoSize> ExtractThumbs(BsonDocument doc)
    {
        var thumbs = new TVector<MyTelegram.Schema.IPhotoSize>();
        if (!doc.Contains("Thumbs") || !doc["Thumbs"].IsBsonArray)
        {
            return thumbs;
        }

        foreach (var item in doc["Thumbs"].AsBsonArray.OfType<BsonDocument>())
        {
            var type = GetString(item, "Type") ?? "m";
            if (type == "i")
            {
                thumbs.Add(new MyTelegram.Schema.TPhotoStrippedSize
                {
                    Type = type,
                    Bytes = ReadBytes(item, "Bytes")
                });
            }
            else if (type == "j")
            {
                thumbs.Add(new MyTelegram.Schema.TPhotoPathSize
                {
                    Type = type,
                    Bytes = ReadBytes(item, "Bytes")
                });
            }
            else
            {
                thumbs.Add(new MyTelegram.Schema.TPhotoSize
                {
                    Type = type,
                    W = GetInt32(item, "W") ?? 0,
                    H = GetInt32(item, "H") ?? 0,
                    Size = GetInt32(item, "Size") ?? 0
                });
            }
        }

        return thumbs;
    }

    private static TVector<MyTelegram.Schema.IVideoSize> ExtractVideoThumbs(BsonDocument doc)
    {
        var videoThumbs = new TVector<MyTelegram.Schema.IVideoSize>();
        if (!doc.Contains("VideoThumbs") || !doc["VideoThumbs"].IsBsonArray)
        {
            return videoThumbs;
        }

        foreach (var item in doc["VideoThumbs"].AsBsonArray.OfType<BsonDocument>())
        {
            videoThumbs.Add(new MyTelegram.Schema.TVideoSize
            {
                Type = GetString(item, "Type") ?? "v",
                W = GetInt32(item, "W") ?? 0,
                H = GetInt32(item, "H") ?? 0,
                Size = GetInt32(item, "Size") ?? 0,
                VideoStartTs = item.Contains("VideoStartTs") && !item["VideoStartTs"].IsBsonNull
                    ? item["VideoStartTs"].ToDouble()
                    : null
            });
        }

        return videoThumbs;
    }

    private static long ResolveDocumentIdForFormat(BsonDocument themeDoc, string? format)
    {
        if (!string.IsNullOrEmpty(format) &&
            themeDoc.Contains("Documents") &&
            themeDoc["Documents"].IsBsonDocument)
        {
            var map = themeDoc["Documents"].AsBsonDocument;
            if (map.Contains(format) && !map[format].IsBsonNull)
            {
                return map[format].ToInt64();
            }

            // Documents map exists, and this format has no document attached.
            return 0L;
        }

        return GetInt64(themeDoc, "DocumentId");
    }

    private static bool HasExplicitFormatMapping(BsonDocument themeDoc, string format)
    {
        return themeDoc.Contains("Documents") &&
               themeDoc["Documents"].IsBsonDocument &&
               themeDoc["Documents"].AsBsonDocument.Contains(format);
    }

    public static long ComputeListHash(TVector<MyTelegram.Schema.ITheme> themes)
    {
        if (themes.Count == 0)
        {
            return 0;
        }

        var values = new List<long>();
        foreach (var theme in themes.OfType<MyTelegram.Schema.TTheme>())
        {
            values.Add(theme.Id);
            values.Add(theme.AccessHash);
            values.Add(theme.Creator ? 1 : 0);
            values.Add(theme.Default ? 1 : 0);
            values.Add(theme.ForChat ? 1 : 0);
            values.Add(ThemeFormatHelper.StableTextHash($"{theme.Slug}\n{theme.Title}\n{theme.Emoticon}"));
            values.Add(theme.Document is MyTelegram.Schema.TDocument doc ? doc.Id : 0);
            values.Add(theme.InstallsCount ?? 0);
            ThemeSettingsSerializer.AppendHashInputs(values, theme.Settings);
        }

        return VectorHashHelper.ComputeNonZeroHash(values);
    }

    private async Task RefreshInstallsCountAsync(long themeId)
    {
        var rows = await InstalledThemes
            .Find(Builders<BsonDocument>.Filter.Eq("ThemeId", themeId))
            .ToListAsync();
        var uniqueUsers = rows.Select(r => GetInt64(r, "UserId")).Where(id => id > 0).Distinct().Count();

        await Themes.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("ThemeId", themeId),
            Builders<BsonDocument>.Update.Set("InstallsCount", uniqueUsers));
    }

    private async Task<BsonDocument?> FindUserThemeEntryAsync(long userId, long themeId)
    {
        return await UserThemes.Find(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.Eq("ThemeId", themeId)))
            .FirstOrDefaultAsync();
    }

    private async Task UpsertUserThemeEntryAsync(long userId, long themeId, bool removed)
    {
        // Delete any legacy rows with different _id shapes (e.g. ObjectId or "user-theme-{uid}-{tid}")
        // before writing the canonical "{userId}:{themeId}" key so _id immutability errors can never occur.
        var key = UserThemeKey(userId, themeId);
        await UserThemes.DeleteManyAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.Eq("ThemeId", themeId),
                Builders<BsonDocument>.Filter.Ne("_id", key)));

        var order = removed ? 0L : await NextUserThemeOrderAsync(userId);
        var doc = new BsonDocument
        {
            ["_id"] = key,
            ["UserId"] = userId,
            ["ThemeId"] = themeId,
            ["Removed"] = removed,
            ["Order"] = order,
            ["SavedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        await UserThemes.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", key),
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    private Task DeleteUserThemeEntryAsync(long userId, long themeId)
    {
        return UserThemes.DeleteManyAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.Eq("ThemeId", themeId)));
    }

    private async Task<string> GenerateUniqueSlugAsync()
    {
        for (var i = 0; i < 8; i++)
        {
            var candidate = ThemeFormatHelper.GenerateRandomSlug();
            var exists = await Themes.Find(Builders<BsonDocument>.Filter.Eq("Slug", candidate)).AnyAsync();
            if (!exists)
            {
                return candidate;
            }
        }

        return ThemeFormatHelper.GenerateRandomSlug(24);
    }

    private async Task<long> NextThemeIdAsync()
    {
        var result = await database.GetCollection<BsonDocument>(CountersCollection).FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.Eq("_id", ThemeIdCounter),
            Builders<BsonDocument>.Update.Inc("seq", 1L),
            new FindOneAndUpdateOptions<BsonDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After
            });

        return 1_000_000_000L + result["seq"].ToInt64();
    }

    private async Task<long> NextUserThemeOrderAsync(long userId)
    {
        var result = await database.GetCollection<BsonDocument>(CountersCollection).FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.Eq("_id", $"saved_themes_order_{userId}"),
            Builders<BsonDocument>.Update.Inc("seq", 1L),
            new FindOneAndUpdateOptions<BsonDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After
            });

        return result["seq"].ToInt64();
    }

    private static long NewAccessHash()
    {
        long value;
        do
        {
            value = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & long.MaxValue;
        } while (value == 0);

        return value;
    }

    private static string UserThemeKey(long userId, long themeId) => $"{userId}:{themeId}";
    private static string InstalledSlotKey(long userId, bool dark) => $"{userId}:{(dark ? 1 : 0)}";

    private static long GetInt64(BsonDocument? doc, string name, long defaultValue = 0) =>
        doc != null && doc.Contains(name) && !doc[name].IsBsonNull ? doc[name].ToInt64() : defaultValue;

    private static int? GetInt32(BsonDocument? doc, string name) =>
        doc != null && doc.Contains(name) && !doc[name].IsBsonNull ? doc[name].ToInt32() : null;

    private static string? GetString(BsonDocument? doc, string name) =>
        doc != null && doc.Contains(name) && !doc[name].IsBsonNull ? doc[name].AsString : null;

    private static bool GetBool(BsonDocument? doc, string name) =>
        doc != null && doc.Contains(name) && !doc[name].IsBsonNull && doc[name].ToBoolean();

    private static byte[] ReadBytes(BsonDocument doc, string name)
    {
        if (!doc.Contains(name) || doc[name].IsBsonNull)
        {
            return [];
        }

        return doc[name].BsonType switch
        {
            BsonType.Binary => doc[name].AsBsonBinaryData.Bytes,
            BsonType.Array => doc[name].AsBsonArray.Select(v => (byte)v.ToInt32()).ToArray(),
            _ => []
        };
    }

    private sealed record ValidatedThemeDocument(long DocumentId, string Format);
}
