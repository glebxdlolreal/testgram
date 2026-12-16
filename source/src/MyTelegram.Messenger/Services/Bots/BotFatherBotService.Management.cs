using JsonSerializer = System.Text.Json.JsonSerializer;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Premium;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Bots;

public partial class BotFatherBotService
{
    internal static bool IsPolicyUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";

    internal static string? ValidateWebApp(BotFatherAppDraft app, bool game = false) =>
        AppShortNameRegex.IsMatch(app.ShortName) && (!game || char.IsAsciiLetter(app.ShortName[0])) ? ValidateWebAppMetadata(app, game) : "error:APP_SHORT_NAME_INVALID";

    private static string? ValidateWebAppMetadata(BotFatherAppDraft app, bool game = false)
    {
        if (app.Title.Length is 0 or > MaxNameLength || app.Title.Any(char.IsControl)) return "error:APP_TITLE_INVALID";
        if (app.Description.Length is 0 or > MaxDescriptionLength) return "error:APP_DESCRIPTION_INVALID";
        if (game) return app.Url.Length == 0 ? null : "error:URL_INVALID";
        return app.Url.Length > 2048 || !IsHttpsUrl(app.Url) ? "error:URL_INVALID" : null;
    }

    private static object WebAppDetails(BsonDocument app, string? preview = null) => new
    {
        id = app.TryGetValue(app.Contains("app_id") ? "app_id" : "id", out var id) && id.IsNumeric ? id.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
        title = GetString(app, "title"), slug = GetString(app, "short_name"),
        description = GetString(app, "description"), url = GetString(app, "url"),
        write = GetBool(app, "request_write_access"), settings = GetBool(app, "has_settings"),
        preview, gif = app.Contains("gif") || app.Contains("document")
    };

    private async Task<string> ManageDirectLinkAsync(long owner, long id, BotFatherCommand command)
    {
        if (!long.TryParse(command.Extra, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var appId) || appId <= 0)
            return "error:APP_INVALID";
        var game = command.Action is "updateGame" or "deleteGame";
        var apps = mongoDatabase.GetCollection<BsonDocument>(game ? GameCollection : AppCollection);
        var filter = new BsonDocument { ["bot_id"] = id, [game ? "id" : "app_id"] = appId };
        if (command.Action is "deleteAppById" or "deleteGame")
            return (await apps.DeleteOneAsync(filter)).DeletedCount == 1 ? JsonSerializer.Serialize(new { id }) : "error:APP_INVALID";
        if (command.App is not { Title: not null, Description: not null, Url: not null } draft) return "error:APP_INVALID";
        draft = draft with { Title = draft.Title.Trim(), Description = draft.Description.Trim(), Url = draft.Url.Trim() };
        if (ValidateWebAppMetadata(draft, game) is { } invalid) return invalid;
        var change = Builders<BsonDocument>.Update.Set("title", draft.Title).Set("description", draft.Description);
        if (!game) change = change.Set("url", draft.Url).Set("hash", Random.Shared.NextInt64(1, long.MaxValue));
        if (draft.Picture.Length > 0)
        {
            if (!await apps.Find(filter).AnyAsync()) return "error:APP_INVALID";
            var media = await PublishPictureAsync(owner, "game_pic", draft.Picture);
            if (media?.Photo == null) return "error:Unable to save photo";
            change = change.Set("photo", game ? media.Photo.ToBytes() : media.Cover.ToBytes());
            var field = game ? "document" : "gif";
            change = media.Gif == null ? change.Unset(field) :
                change.Set(field, game ? media.Gif.ToBytes() : media.Animation.ToBytes());
        }
        var result = await apps.UpdateOneAsync(filter, change);
        return result.MatchedCount == 1 ? JsonSerializer.Serialize(new { id }) : "error:APP_INVALID";
    }

    private async Task<BotFatherWebMedia.Published?> PublishPictureAsync(long owner, string target, string key)
    {
        if (webMedia == null || await webMedia.ResolveAsync(owner, target, key) is not { } bytes) return null;
        return await webMedia.PublishAsync(owner, bytes, target);
    }

    private async Task<string?> PreviewAsync(BsonDocument? source, bool game)
    {
        if (source == null || webMedia == null) return null;
        async Task<string?> AnimationAsync(TDocument document)
        {
            if (document.MimeType == "video/mp4" && document.Size is > 0 and <= BotFatherUpload.MaxBytes &&
                await webMedia.PreviewAsync(document.Id, "mp4") is { } src) return src;
            return await webMedia.PreviewAsync(document.Id, "m");
        }
        foreach (var field in new[] { "DescriptionMedia", game ? "document" : "gif", "photo" })
        {
            if (!source.TryGetValue(field, out var value) || !value.IsBsonBinaryData) continue;
            var bytes = new ReadOnlyMemory<byte>(value.AsBsonBinaryData.Bytes);
            IObject media = game ? field == "photo" ? bytes.Read<IPhoto>() : bytes.Read<IDocument>() : bytes.Read<IMessageMedia>();
            var preview = media switch
            {
                TMessageMediaPhoto { Photo: TPhoto p } => webMedia.PreviewAsync(p.Id, "x"),
                TMessageMediaDocument { Document: TDocument g } => AnimationAsync(g),
                TPhoto p => webMedia.PreviewAsync(p.Id, "x"),
                TDocument g => AnimationAsync(g),
                _ => null
            };
            if (preview != null && await preview is { } url) return url;
        }
        return null;
    }

    private Task<string?> AvatarAsync(BsonDocument user) =>
        webMedia != null && user.TryGetValue("ProfilePhotoId", out var photo) && photo.IsNumeric
            ? webMedia.PreviewAsync(photo.ToInt64(), "a") : Task.FromResult<string?>(null);

    public async Task<string> ManageAsync(long ownerId, BotFatherCommand command)
    {
        if (command.Action == "uploadMedia")
            return webMedia == null ? "error:Unable to save photo" : await webMedia.StageAsync(ownerId, command.Value, command.Extra);

        if (command.Action == "list")
        {
            var bots = await GetUserBotsAsync(ownerId);
            var limit = await premiumLimitResolver.GetLimitAsync(ownerId, PremiumLimit.BotsCreate);
            var ids = bots.Select(BotUserIdOf).ToList();
            var users = await mongoDatabase.GetCollection<BsonDocument>(UserCollection)
                .Find(Builders<BsonDocument>.Filter.In("UserId", ids) & Builders<BsonDocument>.Filter.Ne("ProfilePhotoId", BsonNull.Value))
                .Project(Builders<BsonDocument>.Projection.Include("UserId").Include("ProfilePhotoId")).ToListAsync();
            var avatars = new Dictionary<long, string?>();
            foreach (var batch in users.Chunk(6))
            {
                var urls = await Task.WhenAll(batch.Select(AvatarAsync));
                for (var i = 0; i < batch.Length; i++) avatars[batch[i]["UserId"].ToInt64()] = urls[i];
            }
            return JsonSerializer.Serialize(new { limit, bots = bots.Select(bot => new
                { id = BotUserIdOf(bot), name = BotName(bot), username = BotUsername(bot), avatar = avatars.GetValueOrDefault(BotUserIdOf(bot)) }) });
        }

        if (command.Action == "checkUsername")
        {
            var username = command.Value.Trim().TrimStart('@').ToLowerInvariant();
            return await ValidateWebUsernameAsync(ownerId, username) ?? JsonSerializer.Serialize(new { username });
        }

        var creating = command.Action == "create";
        if (!creating && (command.BotId <= BotUserId || MyTelegramConsts.IsReservedSystemBotUserId(command.BotId)))
            return "error:BOT_INVALID";
        var cache = redis.GetDatabase();
        var lockName = creating ? "botfather:create" : $"botfather:edit:{command.BotId}";
        var claim = Guid.NewGuid().ToString("N");
        if (!await cache.LockTakeAsync(lockName, claim, TimeSpan.FromSeconds(30))) return "error:BUSY";
        try
        {
            if (creating) return await CreateWebBotAsync(ownerId, command.Value.Trim(), command.Extra.Trim().TrimStart('@').ToLowerInvariant(), command.Profile?.About?.Trim() ?? "", command.Profile?.Userpic ?? "");
            var bot = await mongoDatabase.GetCollection<BsonDocument>(BotCollection)
                .Find(new BsonDocument { { "BotUserId", command.BotId }, { "OwnerId", ownerId } }).FirstOrDefaultAsync();
            if (bot == null) return "error:BOT_INVALID";
            return await ManageOwnedAsync(ownerId, bot, command);
        }
        finally { await cache.LockReleaseAsync(lockName, claim); }
    }

    private async Task<string?> ValidateWebUsernameAsync(long ownerId, string username)
    {
        var suffixes = appConfigHelper?.GetStringListValue("bot_allowed_suffixes");
        if (suffixes == null || suffixes.Count == 0) suffixes = ["bot"];
        if (!BotUserNameRegex().IsMatch(username) || !suffixes.Any(suffix => username.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            return "error:USERNAME_INVALID";
        if (await IsAtBotLimitAsync(ownerId) != null) return "error:BOT_CREATE_LIMIT_EXCEEDED";
        if (await queryProcessor.ProcessAsync(new GetUserNameByNameQuery(username)) != null) return "error:USERNAME_OCCUPIED";
        return null;
    }

    private async Task<string> CreateWebBotAsync(long ownerId, string name, string username, string about, string userpic)
    {
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl)) return "error:NAME_INVALID";
        if (about.Length > MaxAboutLength) return "error:ABOUT_INVALID";
        if (await ValidateWebUsernameAsync(ownerId, username) is { } error) return error;
        var avatar = userpic.Length == 0 ? null : await PublishPictureAsync(ownerId, "bot_userpic", userpic);
        if (userpic.Length > 0 && avatar?.Photo == null) return "error:Unable to save photo";
        var created = await DoCreateBotInternalAsync(ownerId, name, username, null, about, avatar?.Photo?.Id);
        await eventBus.PublishAsync(new BotUserChangedEvent(created.BotUserId));
        return JsonSerializer.Serialize(new { id = created.BotUserId });
    }

    private async Task<string> PrepareTransferAsync(long ownerId, BsonDocument bot, string action, string value)
    {
        var botId = BotUserIdOf(bot);
        var cache = redis.GetDatabase();
        var selection = $"botfather:recipient:{ownerId}:{botId}";
        var lifetime = TimeSpan.FromMinutes(5);
        var search = action == "checkTransferRecipient";
        long recipientId;
        if (search)
        {
            if (value.Length is 0 or > 64 || await ResolveUserNameAsync(value) is not long found || found <= 0)
                return "error:User not found.";
            recipientId = found;
        }
        else if (!long.TryParse(value, out recipientId) || recipientId <= 0 ||
                 await cache.StringGetAsync(selection) != recipientId)
            return "error:Please choose the recipient again.";

        var (recipient, problem) = await CheckTransferAsync(ownerId, bot, recipientId);
        if (problem != null) return "error:" + problem;
        if (search)
        {
            await cache.StringSetAsync(selection, recipientId, lifetime);
            return JsonSerializer.Serialize(new { id = recipientId, name = DisplayName(recipient) });
        }

        // The link opens the regular password confirmation. It never grants ownership.
        var key = Guid.NewGuid().ToString("N");
        await cache.StringSetAsync($"botfather:transfer:{ownerId}:{key}", $"{botId}:{recipientId}", lifetime);
        return JsonSerializer.Serialize(new { ok = true, open = $"https://t.me/BotFather?start=transferweb_{key}" });
    }

    internal async Task<(BsonDocument Bot, long Recipient)?> TakeTransferAsync(long ownerId, string key)
    {
        if (key.Length != 32 || !Guid.TryParseExact(key, "N", out _)) return null;
        var value = await redis.GetDatabase().StringGetDeleteAsync($"botfather:transfer:{ownerId}:{key}");
        if (value.IsNullOrEmpty || value.ToString().Split(':') is not [var bot, var user] ||
            !long.TryParse(bot, out var botId) || !long.TryParse(user, out var recipientId)) return null;
        var owned = await mongoDatabase.GetCollection<BsonDocument>(BotCollection)
            .Find(new BsonDocument { ["BotUserId"] = botId, ["OwnerId"] = ownerId }).FirstOrDefaultAsync();
        return owned == null ? null : (owned, recipientId);
    }

    private async Task<string> ManageOwnedAsync(long ownerId, BsonDocument bot, BotFatherCommand command)
    {
        var id = BotUserIdOf(bot);
        var value = command.Value.Trim();
        var extra = command.Extra.Trim();
        var enabled = command.Enabled == true;
        var lang = command.Language.ToLowerInvariant();
        var scope = "TBotCommandScope" + command.Scope;
        if (lang.Length != 0 && (lang.Length != 2 || !lang.All(char.IsAsciiLetter))) return "error:LANG_CODE_INVALID";
        if (command.Scope is not ("Default" or "Users" or "Chats" or "ChatAdmins")) return "error:SCOPE_INVALID";
        var commands = mongoDatabase.GetCollection<BsonDocument>("bot_commands");
        var commandFilter = BotCommandScopeHelper.BuildFilter(id, scope, null, null, lang);
        var info = mongoDatabase.GetCollection<BsonDocument>("bot_info");
        var profile = new BsonDocument { { "BotId", id }, { "LangCode", lang } };
        var update = Builders<BsonDocument>.Update;
        var accessCount = bot.GetValue("AccessUsers", new BsonArray()).AsBsonArray.Count;
        switch (command.Action)
        {
            case "checkTransferRecipient" or "requestTransferBot":
                return await PrepareTransferAsync(ownerId, bot, command.Action, value);
            case "requestBotAccessUsers":
                if (!GetBool(bot, "AccessRestricted") || requestedButtons == null) return "error:BOT_SETTINGS_INVALID";
                var requestId = await requestedButtons.CreateAsync(BotUserId, ownerId, new TKeyboardButton
                {
                    Text = "Allowed users", Type = new TButtonTypeRequestPeer
                    {
                        ButtonId = Random.Shared.Next(1, int.MaxValue), MaxQuantity = 10,
                        PeerType = new TRequestPeerTypeUser { Bot = false }
                    }
                }, id);
                var pendingPicker = await mongoDatabase.GetCollection<BsonDocument>(BotCollection).UpdateOneAsync(
                    new BsonDocument { ["OwnerId"] = ownerId, ["BotUserId"] = id, ["AccessRestricted"] = true },
                    update.Set("AccessRequest", requestId));
                if (pendingPicker.MatchedCount != 1) return "error:BOT_SETTINGS_INVALID";
                return JsonSerializer.Serialize(new { ok = true, webapp_req_id = requestId });
            case "access" when command.Enabled.HasValue:
            case "access_clear" when enabled:
                var accessUpdate = command.Action == "access" ? update.Set("AccessRestricted", enabled) : update.Unset("AccessUsers");
                if (!enabled) accessUpdate = accessUpdate.Unset("AccessUsers");
                accessUpdate = accessUpdate.Unset("AccessRequest");
                var changed = await mongoDatabase.GetCollection<BsonDocument>(BotCollection).UpdateOneAsync(
                    new BsonDocument { ["OwnerId"] = ownerId, ["BotUserId"] = id }, accessUpdate);
                if (changed.MatchedCount != 1) return "error:BOT_INVALID";
                if (!enabled || command.Action == "access_clear") accessCount = 0;
                goto case "getBotAccessInfo";
            case "getBotAccessInfo":
                return JsonSerializer.Serialize(new { ok = true, label = "You", plus_label = $"+{accessCount}", clear_visible = accessCount > 0 });
            case "get" when extra == "usernames":
            case "toggleBotUsername" or "reorderBotUsernames":
                return await ManageUsernamesAsync(ownerId, bot, command);
            case "get":
                var user = await GetBotUserAsync(id);
                if (user == null || GetBool(user, "IsDeleted")) return "error:BOT_INVALID";
                var details = extra is "profile" or "settings" or "launchscreen" ? await info.Find(profile).FirstOrDefaultAsync() : null;
                var defaults = lang == "" ? details : null;
                var profileLanguages = extra == "profile" ? await LoadProfileLanguagesAsync(info, id) : null;
                var commandLists = extra is "commands" or "commandcreate"
                    ? await LoadCommandListsAsync(commands, id)
                    : null;
                var list = commandLists == null ? null : await commands.Find(commandFilter).FirstOrDefaultAsync();
                var menu = extra is "apps" or "menuapp" ? await GetMenuButtonAsync(id) : null;
                var forum = BotForumSettings.Read(bot);
                var apps = extra is "apps" or "games" ? await GetBotAppsAsync(id, extra == "games") : [];
                BsonDocument? selectedApp = null;
                if (extra is "appcreate" or "gamecreate" && value.Length != 0)
                {
                    if (!AppShortNameRegex.IsMatch(value) || (selectedApp = await GetAppAsync(id, value, extra == "gamecreate")) == null)
                        return "error:APP_INVALID";
                }
                var adminRights = new Dictionary<string, string[]>();
                if (extra == "settings")
                {
                    var records = await mongoDatabase.GetCollection<BsonDocument>(BotDefaultAdminRights.Collection)
                        .Find(new BsonDocument("BotId", id)).ToListAsync();
                    foreach (var row in records)
                    {
                        if (row.GetValue("AdminRights", BsonNull.Value) is not BsonDocument stored) continue;
                        adminRights[GetString(row, "Type")] = stored.Elements
                            .Where(element => element.Value.IsBoolean && element.Value.AsBoolean)
                            .Select(element => element.Name).ToArray();
                    }
                }
                return JsonSerializer.Serialize(new
                {
                    id, username = BotUsername(bot), name = lang == "" ? BotName(bot) : GetString(details, "Name"),
                    about = GetString(lang == "" ? user : details, "About"), description = GetString(details, "Description"),
                    profileLanguages, avatar = await AvatarAsync(user),
                    welcomePicture = extra == "profile" ? await PreviewAsync(defaults, false) : null,
                    commands = string.Join('\n', (list?.GetValue("Commands", new BsonArray()).AsBsonArray ?? new BsonArray())
                        .Select(item => $"{item["Command"]} - {item["Description"]}")),
                    ephemeral = (list?.GetValue("Commands", new BsonArray()).AsBsonArray ?? [])
                        .Where(item => GetBool(item.AsBsonDocument, "Ephemeral")).Select(item => item["Command"].AsString),
                    commandScope = command.Scope,
                    commandLists = commandLists?.Select(row => new
                    {
                        scope = GetString(row, "ScopeType")["TBotCommandScope".Length..],
                        lang = GetString(row, "LangCode")
                    }),
                    inline = GetString(user, "BotInlinePlaceholder"), privacy = GetBool(user, "BotPrivacyMode"),
                    feedback = InlineFeedback.Denominator(bot), sameOrigin = WebViewSessionStore.RestrictsOrigin(bot),
                    callbackMode = GetString(bot, "InlineCallbackMode"),
                    groups = !GetBool(user, "BotNochats"), business = GetBool(user, "BotBusiness"),
                    main = GetString(bot, "MainAppUrl"), domain = GetDomain(bot), menu = GetString(menu, "Url"),
                    menuText = GetString(menu, "Text"), paid = GetBool(bot, "PaidBroadcast"),
                    topics = forum.View, manage = forum.Manage, sidebar = forum.Sidebar,
                    access = GetBool(bot, "AccessRestricted"), accessCount, guard = GetBool(bot, "Guard"), guest = GetBool(bot, "Guestchat"), communication = GetBool(bot, "BotToBot"), geo = GetBool(bot, "InlineGeo"),
                    manager = bot.GetValue("CanManageBots", GetBool(user, "BotCanManageBots")).ToBoolean(),
                    policy = GetString(defaults, "PrivacyPolicyUrl"), adminRights,
                    colors = BotLaunchColors.Read(defaults), mode = GetString(bot, "MainAppMode"),
                    placeholderPath = extra == "launchscreen" ? BotLaunchIcon.Decode(BotLaunchColors.ReadIcon(defaults)) ?? "" : "",
                    apps = apps.Select(item => WebAppDetails(item)), app = selectedApp == null ? null :
                        WebAppDetails(selectedApp, await PreviewAsync(selectedApp, extra == "gamecreate"))
                });
            case "splashscreen":
                if (!BotLaunchColors.TryParse(value, out var colors)) return "error:COLOR_INVALID";
                var launch = colors.ElementCount == 0 ? update.Unset("LaunchColors") : update.Set("LaunchColors", colors);
                if (command.Enabled == true)
                {
                    if (extra.Length == 0) launch = launch.Unset("LaunchIcon");
                    else if (BotLaunchIcon.Encode(extra) is { } icon) launch = launch.Set("LaunchIcon", new BsonBinaryData(icon));
                    else return "error:ICON_INVALID";
                }
                await UpdateBotInfoAsync(id, launch);
                break;
            case "policy":
                if (value.Length > 2048 || value.Length > 0 && !IsPolicyUrl(value)) return "error:POLICY_URL_INVALID";
                await UpdateBotInfoAsync(id, value.Length == 0 ? update.Unset("PrivacyPolicyUrl") :
                    update.Set("PrivacyPolicyUrl", new Uri(value).ToString()));
                break;
            case "newApp" or "newGame":
                var game = command.Action == "newGame";
                if (game && !GetBool(bot, "InlineEnabled")) return "error:BOT_INLINE_DISABLED";
                if (command.App is not { Title: not null, Description: not null, ShortName: not null, Url: not null } draft)
                    return "error:APP_INVALID";
                draft = new(draft.Title.Trim(), draft.Description.Trim(), draft.Url.Trim(), draft.ShortName.Trim(), draft.Picture);
                if (ValidateWebApp(draft, game) is { } invalid) return invalid;
                if (await GetAppAsync(id, draft.ShortName, game) != null) return "error:APP_NAME_OCCUPIED";
                var preview = await PublishPictureAsync(ownerId, "game_pic", draft.Picture);
                if (preview?.Photo == null) return "error:Unable to save photo";
                var data = new BsonDocument
                {
                    ["title"] = draft.Title, ["description"] = draft.Description, ["url"] = draft.Url,
                    ["photo"] = preview.Cover.ToBytes()
                };
                if (preview.Animation != null) data["gif"] = preview.Animation.ToBytes();
                if (game) await CreateGameAsync(id, draft.ShortName, data);
                else await CreateAppAsync(id, draft.ShortName, data);
                break;
            case "appWrite" or "appSettings" when command.Enabled.HasValue:
                if (!AppShortNameRegex.IsMatch(extra)) return "error:APP_INVALID";
                var field = command.Action == "appWrite" ? "request_write_access" : "has_settings";
                var edited = await mongoDatabase.GetCollection<BsonDocument>(AppCollection).UpdateOneAsync(
                    new BsonDocument { ["bot_id"] = id, ["short_name"] = extra },
                    update.Set(field, enabled).Set("hash", Random.Shared.NextInt64(1, long.MaxValue)));
                if (edited.MatchedCount == 0) return "error:APP_INVALID";
                break;
            case "updateApp" or "deleteAppById" or "updateGame" or "deleteGame":
                return await ManageDirectLinkAsync(ownerId, id, command);
            case "broadcastInfo":
                var monthly = await botBroadcastLimiter.ReadMonthlyActiveUsersAsync(id);
                var funds = await StarsBalanceHelper.GetAmountAsync(mongoDatabase, id);
                return JsonSerializer.Serialize(new { monthly, requiredUsers = BotBroadcastLimiter.MinMonthlyActiveUsers,
                    balance = funds.Amount + funds.Nanos / 1_000_000_000m, requiredStars = BotBroadcastLimiter.MinStarsBalance,
                    free = BotBroadcastLimiter.FreeMessagesPerSecond, paid = BotBroadcastLimiter.PaidMessagesPerSecond,
                    price = 1m / BotBroadcastLimiter.PaidMessagesPerStar, enabled = GetBool(bot, "PaidBroadcast") });
            case "token":
                if (string.IsNullOrEmpty(BotToken(bot))) return "error:TOKEN_UNAVAILABLE";
                break;
            case "revokeAccessToken":
                await DoRevokeAsync(bot);
                break;
            case "profile":
                if (command.Profile is not { Title: not null, About: not null, Description: not null } fields)
                    return "error:PROFILE_INVALID";
                var title = fields.Title.Trim();
                if (title.Length is 0 or > MaxNameLength || title.Any(char.IsControl) ||
                    fields.About.Length > MaxAboutLength || fields.Description.Length > MaxDescriptionLength)
                    return "error:PROFILE_INVALID";
                if (lang != "" && (fields.Userpic != "" || fields.WelcomePicture != "")) return "error:PROFILE_INVALID";
                var profileChange = update.Set("Name", title).Set("About", fields.About.Trim())
                    .Set("Description", fields.Description.Trim()).Set("UpdatedAt", DateTime.UtcNow);
                var userChange = update.Set("FirstName", title).Set("About", fields.About.Trim());
                // Resolve both claims before publishing either file or changing any profile text.
                var avatarBytes = fields.Userpic == "" || webMedia == null ? null : await webMedia.ResolveAsync(ownerId, "bot_userpic", fields.Userpic);
                var welcomeBytes = fields.WelcomePicture is "" or "0" || webMedia == null ? null :
                    await webMedia.ResolveAsync(ownerId, "welcome_msg_pic", fields.WelcomePicture);
                if (fields.Userpic != "" && avatarBytes == null || fields.WelcomePicture is not ("" or "0") && welcomeBytes == null)
                    return "error:Unable to save photo";
                if (avatarBytes != null)
                {
                    var avatar = await webMedia!.PublishAsync(ownerId, avatarBytes, "bot_userpic");
                    if (avatar?.Photo == null) return "error:Unable to save photo";
                    userChange = userChange.Set("ProfilePhotoId", avatar.Photo.Id).Set("ProfilePhotoUpdateDate", DateTime.UtcNow.ToTimestamp());
                }
                if (fields.WelcomePicture == "0") profileChange = profileChange.Unset("DescriptionMedia");
                if (welcomeBytes != null)
                {
                    var welcome = await webMedia!.PublishAsync(ownerId, welcomeBytes, "welcome_msg_pic");
                    if (welcome == null) return "error:Unable to save photo";
                    profileChange = profileChange.Set("DescriptionMedia", (welcome.Animation ?? welcome.Cover).ToBytes());
                }
                await info.UpdateOneAsync(profile, profileChange, new UpdateOptions { IsUpsert = true });
                if (lang == "")
                {
                    await mongoDatabase.GetCollection<BsonDocument>(BotCollection).UpdateOneAsync(
                        new BsonDocument { { "OwnerId", ownerId }, { "BotUserId", id } }, update.Set("Name", title));
                    await UpdateBotUserAsync(id, userChange);
                }
                await BumpBotInfoVersionAsync(id);
                break;
            case "setCommand" or "reorderCommands" or "addCommandToScopes" or "commands":
                string[] targets = [scope];
                if (command.Action == "addCommandToScopes")
                {
                    if (command.Scope == "Default" || extra == command.Scope || extra is not ("Users" or "Chats" or "ChatAdmins"))
                        return "error:SCOPE_INVALID";
                    targets = [scope, "TBotCommandScope" + extra];
                    extra = "";
                }
                if (!await SaveCommandsAsync(commands, id, lang, targets, command.Action, value, extra, command.Enabled))
                    return "error:BOT_COMMAND_INVALID";
                await BumpBotInfoVersionAsync(id);
                break;
            case "feedback" or "sameOrigin" or "callbackMode":
                UpdateDefinition<BsonDocument> setting;
                if (command.Action == "sameOrigin" && command.Enabled.HasValue)
                    setting = update.Set("SameOrigin", enabled);
                else if (command.Action == "feedback" && value is "0" or "1" or "10" or "100" or "1000")
                    setting = update.Set("InlineFeedback", int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
                else if (command.Action == "callbackMode" && command.Value is "" or "inline" or "auto")
                    setting = value == "" ? update.Unset("InlineCallbackMode") : update.Set("InlineCallbackMode", value);
                else return "error:BOT_SETTINGS_INVALID";
                var result = await mongoDatabase.GetCollection<BsonDocument>(BotCollection).UpdateOneAsync(
                    new BsonDocument { { "OwnerId", ownerId }, { "BotUserId", id } }, setting);
                if (result.MatchedCount != 1) return "error:BOT_INVALID";
                break;
            case "inline" when value.Length <= MaxInlinePlaceholderLength:
                await SetInlineAsync(bot, value.Length == 0 ? null : value);
                break;
            case "domain":
                var domain = NormalizeDomain(value);
                if (value.Length > 0 && domain == null) return "error:DOMAIN_INVALID";
                await SetDomainAsync(bot, domain);
                break;
            case "main" or "menu":
                if (value.Length > 2048 || value.Length != 0 && !IsHttpsUrl(value)) return "error:URL_INVALID";
                if (command.Action == "menu")
                {
                    if (value.Length > 0 && extra.Length is 0 or > MaxMenuButtonTextLength) return "error:BUTTON_TEXT_INVALID";
                    await SetMenuButtonAsync(bot, extra, value.Length == 0 ? null : value);
                }
                else
                {
                    if (extra is not ("" or "compact" or "fullsize" or "fullscreen")) return "error:APP_MODE_INVALID";
                    var mainUpdate = value.Length == 0 ? update.Unset("MainAppUrl").Unset("MainAppMode") : update.Set("MainAppUrl", value);
                    if (value.Length > 0 && extra != "") mainUpdate = mainUpdate.Set("MainAppMode", extra);
                    await mongoDatabase.GetCollection<BsonDocument>(BotCollection).UpdateOneAsync(
                        new BsonDocument { { "OwnerId", ownerId }, { "BotUserId", id } }, mainUpdate);
                    await SetBotHasMainAppAsync(id, value.Length > 0);
                }
                break;
            case "replaceRights" when value is "group" or "broadcast":
                var available = value == "group" ? BotDefaultAdminRights.GroupChoices : BotDefaultAdminRights.BroadcastChoices;
                var rights = new BsonDocument();
                foreach (var right in extra.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!available.Any(item => item.Field == right)) return "error:RIGHT_INVALID";
                    rights[right] = true;
                }
                await BotDefaultAdminRights.SetAsync(mongoDatabase, id, value, BotDefaultAdminRights.FromDocument(rights));
                await BumpBotInfoVersionAsync(id);
                break;
            case "groups" when command.Enabled.HasValue: await SetNoChatsAsync(bot, !enabled); break;
            case "privacy" when command.Enabled.HasValue: await SetPrivacyModeAsync(bot, enabled); break;
            case "business" when command.Enabled.HasValue: await SetBusinessModeAsync(bot, enabled); break;
            case "paid" when command.Enabled.HasValue:
                if (enabled && await GetPaidBroadcastProblemAsync(bot, refreshProfile: false) is { } problem) return "error:" + problem;
                await botBroadcastLimiter.SetPaidBroadcastAsync(id, enabled);
                break;
            case "topics" or "manage" or "sidebar" or "guest" or "communication" or "geo" or "manager" or "guard" when command.Enabled.HasValue:
                await BotForumSettings.SetAsync(mongoDatabase, ownerId, id, command.Action == "topics" ? enabled : null,
                    command.Action == "manage" ? enabled : null, command.Action == "sidebar" ? enabled : null,
                    command.Action == "guest" ? enabled : null, command.Action == "communication" ? enabled : null,
                    command.Action == "geo" ? enabled : null, command.Action == "manager" ? enabled : null,
                    command.Action == "guard" ? enabled : null);
                break;
            default: return "error:BOT_SETTINGS_INVALID";
        }
        return JsonSerializer.Serialize(new { id });
    }

    private async Task<string> ManageUsernamesAsync(long ownerId, BsonDocument bot, BotFatherCommand command)
    {
        var id = BotUserIdOf(bot);
        var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(id));
        if (user is not { Bot: true } || user.IsDeleted == true || user.UserId != id) return "error:BOT_INVALID";
        var basic = user.UserName ?? BotUsername(bot);
        var current = UsernameListEditor.Effective(user.Usernames.ToUsernameItems(), basic);
        // Legacy BotFather records use "user-{number}" and have no UserAggregate to receive edits.
        var aggregateId = UserId.Create(id);
        var canEdit = user.Id == aggregateId.Value && UsernameListEditor.HasCollectibles(current);
        if (command.Action == "get")
            return JsonSerializer.Serialize(new
            {
                id, name = BotName(bot), username = basic, canEdit,
                usernames = current.Select(item => new { username = item.Username, active = item.Active })
            });
        if (!canEdit) return "error:USERNAME_EDIT_UNAVAILABLE";

        IReadOnlyList<UsernameItem>? updated;
        try
        {
            if (command.Action == "toggleBotUsername")
            {
                if (command.Enabled is not bool active || !active && current.Count(item => item.Active) <= 1)
                    return "error:USERNAME_INVALID";
                updated = UsernameListEditor.Toggle(current, command.Value, active, forBot: true);
                if (updated == null) return "error:USERNAME_NOT_MODIFIED";
            }
            else updated = UsernameListEditor.Reorder(current, command.Value.Split(','));
        }
        catch (RpcException error)
        {
            return "error:" + error.RpcError.Message;
        }
        if (updated != null)
        {
            var request = RequestInfo.Empty with
            {
                UserId = ownerId, ReqMsgId = DateTime.UtcNow.Ticks, RequestId = Guid.NewGuid(),
                Date = DateTime.UtcNow.ToTimestamp()
            };
            var result = await commandBus.PublishAsync(new SetUsernamesCommand(aggregateId, request, updated.ToList(), current));
            if (!result.IsSuccess) return "error:OPERATION_FAILED";
        }
        return JsonSerializer.Serialize(new { id });
    }

    internal static async Task<string[]> LoadProfileLanguagesAsync(IMongoCollection<BsonDocument> info, long botId)
    {
        var filter = Builders<BsonDocument>.Filter;
        var selection = filter.Eq("BotId", botId) & filter.Regex("LangCode", new BsonRegularExpression(@"^[a-z]{2}\z"));
        using var languages = await info.DistinctAsync<string>("LangCode", selection);
        return (await languages.ToListAsync()).Order(StringComparer.Ordinal).ToArray();
    }

    internal static Task<List<BsonDocument>> LoadCommandListsAsync(IMongoCollection<BsonDocument> commands, long botId)
    {
        var filter = Builders<BsonDocument>.Filter;
        var selection = filter.Eq("BotId", botId) & filter.Eq("PeerId", BsonNull.Value) & filter.Eq("UserId", BsonNull.Value)
            & filter.In("ScopeType", new[] { nameof(TBotCommandScopeDefault), nameof(TBotCommandScopeUsers),
                nameof(TBotCommandScopeChats), nameof(TBotCommandScopeChatAdmins) })
            & filter.Regex("LangCode", new BsonRegularExpression("^(?:[a-z]{2})?$"));
        return commands.Find(selection).SortBy(row => row["LangCode"]).ThenBy(row => row["ScopeType"])
            .Project(Builders<BsonDocument>.Projection.Include("LangCode").Include("ScopeType").Exclude("_id")).ToListAsync();
    }

    private static async Task<bool> SaveCommandsAsync(IMongoCollection<BsonDocument> commands, long id, string lang,
        string[] scopes, string action, string value, string replace, bool? ephemeral)
    {
        var filters = scopes.ToDictionary(scope => scope, scope => BotCommandScopeHelper.BuildFilter(id, scope, null, null, lang));
        List<BsonDocument> saved = action == "commands" ? [] :
            await commands.Find(Builders<BsonDocument>.Filter.Or(filters.Values)).ToListAsync();
        // Validate every list under the bot edit lock before writing either scope.
        var writes = new List<WriteModel<BsonDocument>>();
        foreach (var (scope, filter) in filters)
        {
            var current = saved.FirstOrDefault(row => row["ScopeType"] == scope);
            var entries = action == "commands" ? ParseWebCommands(value) :
                ChangeWebCommands(current?["Commands"].AsBsonArray ?? [], value, replace, action == "reorderCommands", ephemeral);
            if (entries == null) return false;
            if (entries.Count == 0) writes.Add(new DeleteOneModel<BsonDocument>(filter));
            else writes.Add(new UpdateOneModel<BsonDocument>(filter, Builders<BsonDocument>.Update
                .Set("BotId", id).Set("ScopeType", scope).Set("LangCode", lang)
                .Set("PeerId", BsonNull.Value).Set("UserId", BsonNull.Value)
                .Set("Commands", entries).Set("UpdatedAt", DateTime.UtcNow)) { IsUpsert = true });
        }
        await commands.BulkWriteAsync(writes);
        return true;
    }

    internal static BsonArray? ChangeWebCommands(BsonArray existing, string value, string replace, bool reorder, bool? ephemeral = null)
    {
        var rows = existing.ToList();
        if (reorder)
        {
            var names = value.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var byName = rows.ToDictionary(row => row["Command"].AsString);
            if (names.Distinct().Count() != names.Length || names.Any(name => !byName.ContainsKey(name))) return null;
            return new BsonArray(names.Select(name => byName[name]));
        }

        if (ParseWebCommands(value) is not { Count: 1 } parsed) return null;
        var index = rows.FindIndex(row => row["Command"].AsString == replace);
        if (replace.Length != 0 && index < 0) return null;
        if (ephemeral ?? (index >= 0 && GetBool(rows[index].AsBsonDocument, "Ephemeral")))
            parsed[0].AsBsonDocument["Ephemeral"] = true;
        if (index >= 0) rows[index] = parsed[0];
        else rows.Add(parsed[0]);
        return rows.Count <= MaxCommandCount && rows.Select(x => x["Command"].AsString).Distinct().Count() == rows.Count
            ? new BsonArray(rows) : null;
    }

    internal static BsonArray? ParseWebCommands(string text)
    {
        var entries = new BsonArray();
        var names = new HashSet<string>();
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(" - ", 2, StringSplitOptions.TrimEntries);
            var name = parts[0].TrimStart('/').ToLowerInvariant();
            if (parts.Length != 2 || !BotCommandNameRegex().IsMatch(name) || !names.Add(name) ||
                parts[1].Length is 0 or > 256 || entries.Count >= MaxCommandCount) return null;
            entries.Add(new BsonDocument { { "Command", name }, { "Description", parts[1] } });
        }
        return entries;
    }
}
