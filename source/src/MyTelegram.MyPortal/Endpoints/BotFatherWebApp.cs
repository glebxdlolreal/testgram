using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using MongoDB.Driver;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.MyPortal.Services;
using StackExchange.Redis;

namespace MyTelegram.MyPortal.Endpoints;

internal static partial class BotFatherEndpoints
{
    private static readonly Dictionary<string, string> Toggles = new()
    {
        ["mgr"] = "manager", ["gst"] = "guest", ["grd"] = "guard", ["access"] = "access", ["access_clear"] = "access_clear", ["loop"] = "communication", ["biz"] = "business",
        ["btfrm"] = "topics", ["btfnu"] = "manage", ["btfsb"] = "sidebar", ["priv"] = "privacy",
        ["grps"] = "groups", ["flskp"] = "paid", ["ingeo"] = "geo", ["sor"] = "sameOrigin"
    };

    private static void MapWebApp(IEndpointRouteBuilder routes, string contentRoot)
    {
        var root = Path.Combine(contentRoot, "BotFather");
        var assets = Path.Combine(root, "public");
        var types = new FileExtensionContentTypeProvider();
        foreach (var path in Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories))
        {
            if (!types.TryGetContentType(path, out var type)) continue;
            var url = "/" + Path.GetRelativePath(assets, path).Replace('\\', '/');
            routes.MapGet(url == "/index.html" ? "/" : url, () => Results.File(path, type));
        }

        // Register only known page names. Requests never supply filesystem paths.
        var pages = Directory.EnumerateFiles(Path.Combine(root, "pages"), "*.html")
            .ToDictionary(file => Path.GetFileNameWithoutExtension(file), File.ReadAllText);
        routes.MapGet("/botfather", Page("home"));
        routes.MapGet("/botfather/create", Page("create"));
        routes.MapGet("/botfather/bot/{id:long}", Page("card"));
        foreach (var name in pages.Keys.Except(["row", "home", "empty", "search", "create", "card"]))
            routes.MapGet("/botfather/bot/{id:long}/" + name, Page(name));
        routes.MapGet("/botfather/bot/{id:long}/commands/{command}", Page("commandcreate"));
        routes.MapGet("/botfather/bot/{id:long}/apps/{slug}", Page("appcreate"));
        routes.MapGet("/botfather/bot/{id:long}/gamescreate", Page("gamecreate"));
        routes.MapGet("/botfather/bot/{id:long}/games/{slug}", Page("gamecreate"));
        routes.MapGet("/botfather/media/{key}", async Task<IResult> (string key, IConnectionMultiplexer redis) =>
        {
            var video = key.EndsWith(".mp4", StringComparison.Ordinal);
            if (video) key = key[..^4];
            if (!BotFatherUpload.IsId(key)) return Results.NotFound();
            var bytes = (byte[]?)await redis.GetDatabase().StringGetAsync(BotFatherUpload.Preview(key));
            if (bytes == null) return Results.NotFound();
            if (video)
                return bytes.Length > 12 && bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8)
                    ? Results.Bytes(bytes, "video/mp4", enableRangeProcessing: true) : Results.NotFound();
            return Results.Bytes(bytes, bytes.AsSpan().StartsWith("GIF8"u8) ? "image/gif" : "image/jpeg");
        });
        routes.MapPost("/botfather/api", WebActionAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(BotFatherUpload.MaxBytes + 64 * 1024));

        Delegate Page(string name) => (HttpContext context, IMongoDatabase database, IConnectionMultiplexer redis,
            IEventBus bus, IPortalCommandWaiter waiter, CancellationToken ct) =>
        {
            if (!context.Request.Headers.ContainsKey("X-Telegram-Init-Data"))
                return Task.FromResult(Results.File(Path.Combine(assets, "index.html"), "text/html; charset=utf-8"));
            long.TryParse(context.Request.RouteValues["id"]?.ToString(), out var id);
            var language = name is "commands" or "commandcreate" or "profile"
                ? context.Request.Query["lang"].ToString().ToLowerInvariant() : "";
            var scope = name is "commands" or "commandcreate" ? context.Request.Query["scope"].ToString() : "";
            var editing = context.Request.RouteValues["command"]?.ToString() ?? "";
            var slug = context.Request.RouteValues["slug"]?.ToString() ?? "";
            var action = name is "home" or "create" ? "list" : "get";
            return DispatchAsync(context, new BotFatherCommand(action, id, Value: slug, Extra: name, Language: language,
                Scope: scope.Length == 0 ? "Default" : scope), database,
                redis, bus, waiter, ct, data => Render(pages, name, data, language, editing),
                renderCard: name == "card" ? (data, token) => Render(pages, name, data, language, editing, token) : null);
        };
    }

    private static IResult MediaError(string code) => Results.Ok(new { error = WebUtility.HtmlEncode(code) });
    private static IResult WebError(string code) => Results.Ok(new { ok = false, error = WebUtility.HtmlEncode(code) });

    private static IResult PageError(string code) => Results.Ok(new
    {
        v = 581, t = "BotFather", h = $"<main class=\"tm-main\"><p class=\"help-text\">{WebUtility.HtmlEncode(code)}</p></main>",
        s = new { backButton = "/botfather" }, j = "error"
    });

    private static readonly (string Top, string Bottom)[] AvatarGradients =
    [
        ("#ff885e", "#ff516a"), ("#ffcd6a", "#ffa85c"), ("#82b1ff", "#665fff"),
        ("#a0de7e", "#54cb68"), ("#53edd6", "#28c9b7"), ("#72d5fd", "#2a9ef1"), ("#e0a2f3", "#d669ed")
    ];

    internal static string Avatar(long id, string name)
    {
        var (top, bottom) = AvatarGradients[id % AvatarGradients.Length];
        var words = Regex.Matches(name, @"[\p{L}\p{Nd}][^\s]*");
        var initials = words.Count == 0 ? StringInfo.GetNextTextElement(name.Trim()) :
            StringInfo.GetNextTextElement(words[0].Value) +
            (words.Count > 1 ? StringInfo.GetNextTextElement(words[^1].Value) : "");
        var label = WebUtility.HtmlEncode(initials.ToUpperInvariant());
        var svg = $$"""<svg width="160" height="160" preserveAspectRatio="none" viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg"><defs><linearGradient id="g" x1="0%" x2="0%" y1="0%" y2="100%"><stop offset="0%" stop-color="{{top}}"/><stop offset="100%" stop-color="{{bottom}}"/></linearGradient></defs><style>text{font:600 44px -apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif,'Apple Color Emoji','Segoe UI Emoji','Segoe UI Symbol';-webkit-user-select:none;user-select:none}</style><rect width="100" height="100" fill="url(#g)"/><text text-anchor="middle" x="50" y="66" fill="#fff">{{label}}</text></svg>""";
        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }

    internal static string FillTemplate(string template, JsonElement bot, string? token = null)
    {
        var name = bot.GetProperty("name").GetString() ?? "";
        var username = bot.GetProperty("username").GetString() ?? "";
        var avatar = bot.TryGetProperty("avatar", out var image) && image.ValueKind == JsonValueKind.String &&
            image.GetString() is { } src && src.StartsWith(BotFatherUpload.MediaPath, StringComparison.Ordinal) && BotFatherUpload.IsId(src[BotFatherUpload.MediaPath.Length..]) ? src : Avatar(bot.GetProperty("id").GetInt64(), name.Length > 0 ? name : username);
        return Regex.Replace(template, @"\{(ID|NAME|USERNAME|AVATAR|TOKEN)\}", match => match.Value switch
        {
            "{ID}" => bot.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture),
            "{NAME}" => WebUtility.HtmlEncode(name),
            "{USERNAME}" => WebUtility.HtmlEncode(username),
            "{TOKEN}" => WebUtility.HtmlEncode(token ?? ""),
            _ => avatar
        });
    }

    internal static Dictionary<string, object?> PageState(string name, JsonElement data, string language, string editing)
    {
        var state = new Dictionary<string, object?>();
        if (name == "home") return state;
        if (name is "create")
        {
            state["backButton"] = "/botfather";
            return state;
        }

        var id = data.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var path = $"/botfather/bot/{id}";
        state["botId"] = id;
        state["backButton"] = name switch
        {
            "card" => "/botfather",
            "usernames" => path + "/profile",
            "commandcreate" => path + "/commands" + (language == "" ? "" : "?lang=" + Uri.EscapeDataString(language)),
            "mainapp" or "menuapp" or "appcreate" => path + "/apps",
            "gamecreate" => path + "/games",
            "launchscreen" => path + "/mainapp",
            "inline" => path + "/settings",
            _ => path
        };
        if (name is "apps" or "mainapp" or "menuapp" or "appcreate" or "launchscreen") state["appsFrom"] = "";
        if (name is "appcreate" or "gamecreate") state["editingGame"] = data.GetProperty("app") is { ValueKind: JsonValueKind.Object } edited ? edited.GetProperty("id").GetString() : false;
        if (name == "commandcreate") state["editingCommand"] = editing;
        if (name is "profile" or "commands" or "commandcreate") state["lang"] = language == "" ? null : language;
        if (name == "launchscreen")
        {
            foreach (var key in new[] { "bg_color", "bg_dark_color", "header_color", "header_dark_color" })
                state[key] = data.GetProperty("colors").TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
            state["mode"] = "light";
            state["placeholder_path"] = data.GetProperty("placeholderPath").GetString();
        }
        return state;
    }

    // Only the fields used by this page enter its HTML. Keep the internal management response private.
    internal static string PageFields(string name, JsonElement bot)
    {
        string[] fields = name switch
        {
            "card" => ["username"],
            "profile" => ["username", "about", "description", "profileLanguages"],
            "usernames" => ["usernames", "canEdit"],
            "commands" or "commandcreate" => ["commands", "ephemeral", "commandScope", "commandLists"],
            "settings" => ["manager", "guest", "guard", "access", "accessCount", "communication", "business", "topics", "manage", "sidebar",
                "groups", "privacy", "paid", "inline", "adminRights", "policy", "callbackMode"],
            "inline" => ["inline", "geo", "feedback"],
            "games" => ["username", "inline", "apps"],
            "login" => ["domain"],
            "apps" => ["username", "apps", "main", "menu", "sameOrigin"],
            "appcreate" or "gamecreate" => ["app"],
            "mainapp" => ["main", "mode"],
            "menuapp" => ["menu", "menuText"],
            _ => []
        };
        if (fields.Length == 0) return "";
        var values = fields.ToDictionary(key => key, key => bot.GetProperty(key));
        if (name == "profile" && bot.TryGetProperty("welcomePicture", out var picture)) values["welcomePicture"] = picture;
        return WebUtility.HtmlEncode(JsonSerializer.Serialize(values));
    }

    internal static string HomeHtml(Dictionary<string, string> pages, JsonElement data)
    {
        var bots = data.GetProperty("bots");
        if (bots.GetArrayLength() == 0) return pages["empty"];
        var rows = bots.EnumerateArray().Select(bot => FillTemplate(pages["row"], bot));
        return pages["home"].Replace("{SEARCH}", pages["search"])
            .Replace("{ROWS}", string.Concat(rows));
    }

    internal static string PageScript(string name)
    {
        var controller = name switch
        {
            "home" => "BotList", "create" => "CreateBot", "card" => "BotGeneral",
            "profile" => "BotProfile", "usernames" => "BotUsernames", "commands" => "BotCommandsList",
            "commandcreate" => "BotCommandEdit", "settings" or "login" => "BotSettings",
            "inline" => "BotSettingsInline", "menuapp" => "BotMenuApp", "mainapp" => "BotMainApp",
            "payments" => "BotPayments", "games" => "BotGames", "apps" => "BotApps",
            "appcreate" => "BotAppEdit", "gamecreate" => "BotGameEdit", "launchscreen" => "BotLaunchScreen", "transfer" => "TransferBot",
            _ => null
        };
        return "TWebApp.init('/botfather')\n" + (controller == null ? "" : $"{controller}.init()\n");
    }

    internal static IResult Render(Dictionary<string, string> pages, string name, JsonElement data, string language, string editing, string? token = null)
    {
        var html = pages[name == "gamecreate" ? "appcreate" : name];
        if (name is "home")
        {
            html = HomeHtml(pages, data);
        }
        else if (name != "create")
        {
            if (name == "card" && string.IsNullOrEmpty(token)) return PageError("TOKEN_UNAVAILABLE");
            html = FillTemplate(html, data, name == "card" ? token : null);
            var fields = PageFields(name, data);
            if (fields.Length > 0) html = html.Replace("<main ", $"<main data-fields=\"{fields}\" ");
        }
        var state = PageState(name, data, language, editing);
        if (name is "home" && data.GetProperty("bots").GetArrayLength() > 0)
            state["limit"] = data.GetProperty("limit").GetInt32();
        var result = new Dictionary<string, object> { ["v"] = 581, ["t"] = "BotFather", ["h"] = html, ["j"] = PageScript(name) };
        if (state.Count != 0) result["s"] = state;
        return Results.Ok(result);
    }

    private static async Task<IResult> WebActionAsync(HttpContext context, IMongoDatabase database,
        IConnectionMultiplexer redis, IEventBus bus, IPortalCommandWaiter waiter, CancellationToken ct)
    {
        if (!context.Request.HasFormContentType) return Results.BadRequest();
        var form = await context.Request.ReadFormAsync(ct);
        var method = form["method"].ToString();
        if (method != "uploadMedia" && context.Request.ContentLength > 112 * 1024) return Results.StatusCode(413);
        if (method == "auth")
        {
            if (form["_auth"].Count != 1) return Results.Unauthorized();
            context.Request.Headers["X-Telegram-Init-Data"] = form["_auth"];
            return await DispatchAsync(context, new("auth"), database, redis, bus, waiter, ct,
                _ => Results.Ok(new { ok = true, api_url = "/botfather/api" }));
        }

        if (method == "uploadMedia")
        {
            var target = form["target"].ToString();
            if (!BotFatherUpload.IsTarget(target) || form.Files.Count != 1 || form.Files["file"] is not { } media)
                return MediaError("File is empty");
            return await DispatchAsync(context, new("uploadMedia", Value: target, Extra: Guid.NewGuid().ToString("N")),
                database, redis, bus, waiter, ct, data => Results.Ok(data), media);
        }
        if (method == "uploadIcon")
        {
            if (form.Files.Count != 1 || form.Files["file"] is not { Length: > 0 and <= 102400 } file)
                return WebError("Use a 512x512 SVG up to 100 KB.");
            using var stream = file.OpenReadStream();
            return await DispatchAsync(context, new("auth"), database, redis, bus, waiter, ct, _ => LaunchIconPreview(stream));
        }
        var command = ParseAction(form);
        if (command == null) return WebError("BOT_SETTINGS_INVALID");
        return await DispatchAsync(context, command, database, redis, bus, waiter, ct, data => method switch
        {
            "requestDeleteBot" => Results.Ok(new { ok = true, open = $"https://t.me/BotFather?start=deletebot_{data.GetProperty("username").GetString()}" }),
            "checkTransferRecipient" => Results.Ok(new
            {
                ok = true, id = data.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture),
                name = WebUtility.HtmlEncode(data.GetProperty("name").GetString()),
                userpic = Avatar(data.GetProperty("id").GetInt64(), data.GetProperty("name").GetString() ?? "")
            }),
            "requestBotAccessUsers" or "getBotAccessInfo" or "requestTransferBot" => Results.Ok(data),
            "changeSettings" when command.Action is "access" or "access_clear" => Results.Ok(data),
            "getBroadcastInfo" => Results.Ok(data),
            "createBot" => Results.Ok(new { ok = true, bot_id = data.GetProperty("id"), msg = "Bot created." }),
            "checkBotUsername" => Results.Ok(new { ok = true, username = data.GetProperty("username") }),
            _ => Results.Ok(new { ok = true, msg = "Saved." })
        });
    }

    internal static BotFatherCommand? ParseAction(IFormCollection form)
    {
        string Read(string key) => form[key].ToString();
        var method = Read("method");
        var lang = Read("lang_code");
        var profile = new BotFatherProfile(Read("title"), Read("about"), Read("welcome_msg"), Read("userpic"), Read("welcome_msg_pic"));
        var pic = Read("app_pic");
        if (profile.Userpic != "" && (!BotFatherUpload.IsId(profile.Userpic) || method is not ("createBot" or "updateBotProfile") || lang != "") ||
            profile.WelcomePicture != "" && (method != "updateBotProfile" || lang != "" ||
                profile.WelcomePicture != "0" && !BotFatherUpload.IsId(profile.WelcomePicture)) ||
            pic != "" && (method != "setApp" || !BotFatherUpload.IsId(pic) || Read("delete") != "")) return null;
        if (method == "checkBotUsername") return new("checkUsername", Value: Read("username"));
        if (method == "createBot") return new("create", Value: profile.Title, Extra: Read("username"), Profile: profile);
        if (!long.TryParse(Read("bid"), out var id) || id <= 0) return null;
        switch (method)
        {
            case "checkTransferRecipient" when Read("username").Length is > 0 and <= 64:
                return new(method, id, Read("username"));
            case "requestTransferBot" when long.TryParse(Read("recipient_id"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var recipientId) && recipientId > 0:
                return new(method, id, Read("recipient_id"));
            case "requestBotAccessUsers" or "getBotAccessInfo": return new(method, id);
            case "getAccessToken" when form.Count == 2: return new("token", id);
            case "revokeAccessToken" when form.Count == 2: return new("revokeAccessToken", id);
            case "requestDeleteBot" when form.Count == 2: return new("get", id, Extra: "card");
            case "getBroadcastInfo": return new("broadcastInfo", id);
            case "setApp" when Read("type") is "game" or "app":
                var game = Read("type") == "game";
                if (game && Read("webview_url") != "") return null;
                var entryId = Read("game_id");
                if (entryId != "" && (!long.TryParse(entryId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId <= 0))
                    return null;
                if (entryId != "" && Read("delete") is "1" or "true")
                    return new(game ? "deleteGame" : "deleteAppById", id, Extra: entryId);
                if (Read("delete") != "" || !form.ContainsKey("title") || !form.ContainsKey("desc") ||
                    !game && !form.ContainsKey("webview_url")) return null;
                var draft = new BotFatherAppDraft(Read("title"), Read("desc"), Read("webview_url"), Read("short_name"), pic);
                if (entryId == "") return pic == "" ? null : new(game ? "newGame" : "newApp", id, App: draft);
                return new(game ? "updateGame" : "updateApp", id, Extra: entryId, App: draft);
            case "toggleBotUsername" when Read("active") is "1" or "0" &&
                Regex.IsMatch(Read("username"), @"\A[a-zA-Z0-9_]{1,32}\z"):
                return new(method, id, Read("username"), Enabled: Read("active") == "1");
            case "reorderBotUsernames":
                var order = form["order[]"];
                if (order.Count is 0 or > 10 || order.Any(item => item == null ||
                    !Regex.IsMatch(item, @"\A[a-zA-Z0-9_]{1,32}\z"))) return null;
                return new(method, id, order.ToString());
            case "updateBotProfile" when form.ContainsKey("about") && form.ContainsKey("welcome_msg"):
                return new("profile", id, Language: lang, Profile: profile);
            case "updateMainApp" when form.ContainsKey("webview_url"):
                return new("main", id, Read("webview_url"), Read("mode"));
            case "setCommand":
                var scopes = form["scopes[]"].Select(item => item switch
                {
                    "users" => "Users", "chats" => "Chats", "chatadmins" => "ChatAdmins", _ => ""
                }).ToArray();
                if (scopes.Length is < 1 or > 3 || scopes.Contains("") || scopes.Distinct().Count() != scopes.Length ||
                    Read("ephemeral") is not ("" or "false" or "0" or "true" or "1") ||
                    !Regex.IsMatch(Read("command"), @"\A[a-z0-9_]{1,32}\z") || Read("description").IndexOfAny(['\r', '\n']) >= 0) return null;
                bool? ephemeral = Read("ephemeral") == "" ? null : Read("ephemeral") is "true" or "1";
                var entry = Read("command") + " - " + Read("description");
                if (scopes.Length == 2)
                    return Read("replace") == "" ? new("addCommandToScopes", id, entry, scopes[1], lang, scopes[0], Enabled: ephemeral) : null;
                return new("setCommand", id, entry, Read("replace"), lang, scopes.Length == 3 ? "Default" : scopes[0], Enabled: ephemeral);
            case "reorderCommands":
                var target = Read("scope");
                if (target is not ("" or "Default" or "Users" or "Chats" or "ChatAdmins")) return null;
                return new("reorderCommands", id, Read("commands[]"), Language: lang, Scope: target == "" ? "Default" : target);
            case "changeSettings":
                break;
            default:
                return null;
        }
        if (form.ContainsKey("settings[app]"))
        {
            foreach (var field in new[] { "write", "settings" })
                if (Read($"settings[{field}]") is "true" or "false")
                    return new(field == "write" ? "appWrite" : "appSettings", id, Extra: Read("settings[app]"),
                        Enabled: Read($"settings[{field}]") == "true");
            return null;
        }
        string[] colors = ["bg_color", "bg_dark_color", "header_color", "header_dark_color"];
        if (colors.All(color => form.ContainsKey($"settings[splashscreen][{color}]")))
        {
            const string icon = "settings[splashscreen][placeholder_path]";
            return new("splashscreen", id, string.Join(',', colors.Select(color => Read($"settings[splashscreen][{color}]"))),
                Read(icon), Enabled: form.ContainsKey(icon));
        }
        if (form.ContainsKey("settings[infdb]")) return new("feedback", id, Read("settings[infdb]"));
        if (form["settings[cbm]"].Count == 1) return new("callbackMode", id, Read("settings[cbm]"));
        foreach (var (key, action) in Toggles)
        {
            var value = Read($"settings[{key}]");
            if (value is not ("1" or "0" or "true" or "false")) continue;
            return new(action, id, Enabled: (value is "1" or "true") != (key == "btfnu"));
        }
        foreach (var type in new[] { "group", "broadcast" })
        {
            var key = $"settings[{type}_admin_rights]";
            if (!form.ContainsKey(key + "[]") && !(form.ContainsKey(key) && Read(key) == "")) continue;
            var rights = form[key + "[]"].Select(field => string.Concat((field ?? "").Split('_')
                .Select(part => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(part))));
            return new("replaceRights", id, type, string.Join(',', rights));
        }
        if (form.ContainsKey("settings[menu_button]") && Read("settings[menu_button]") == "") return new("menu", id);
        if (form.ContainsKey("settings[menu_button][url]"))
            return new("menu", id, Read("settings[menu_button][url]"), Read("settings[menu_button][title]"));
        if (form.ContainsKey("settings[privacy_policy_url]")) return new("policy", id, Read("settings[privacy_policy_url]"));
        if (form.ContainsKey("settings[domain]")) return new("domain", id, Read("settings[domain]"));
        if (form.ContainsKey("settings[inph]")) return new("inline", id, Read("settings[inph]"));
        if (Read("settings[inline]") is "0" or "true" or "1") return new("inline", id, Read("settings[inline]") == "0" ? "" : "Search…");
        return null;
    }
}
