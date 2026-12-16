extern alias MyPortal;
using EventFlow.Queries;
using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using MyTelegram.Domain.Aggregates.Photo;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Services.Gifs;
using MyTelegram.Schema.Extensions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Formats.Gif;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Services.Services;
using Moq;
using StackExchange.Redis;
using System.Text.Json;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using System.Xml.Linq;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;
using PortalWaiter = MyPortal::MyTelegram.MyPortal.Services.IPortalCommandWaiter;
using MiniApp = MyPortal::MyTelegram.MyPortal.Endpoints.BotFatherEndpoints;

namespace MyTelegram.Messenger.Tests.Bots;

public class BotFatherWebTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";
    private const long Now = 1800000000;

    private static Dictionary<string, string> Pages() => Directory
        .EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "BotFather", "pages"), "*.html")
        .ToDictionary(file => Path.GetFileNameWithoutExtension(file), File.ReadAllText);

    [Fact]
    public void Empty_home_offers_creation_without_search_or_results()
    {
        var pages = Pages();
        var empty = MiniApp.HomeHtml(pages, JsonSerializer.SerializeToElement(new { bots = Array.Empty<object>() }));
        Assert.Contains("href=\"/botfather/create\"", empty);
        Assert.Contains("What is BotFather?", empty);
        Assert.DoesNotContain("js-results", empty);
        Assert.DoesNotContain("type=\"search\"", empty);
        Assert.DoesNotContain("tm-row-pic", empty);
        var populated = MiniApp.HomeHtml(pages, JsonSerializer.SerializeToElement(new
        {
            bots = new[] { new { id = 42, name = "Alpha & Beta", username = "sample_bot" } }
        }));
        Assert.Contains("type=\"search\"", populated);
        Assert.Contains("Alpha &amp; Beta", populated);
        Assert.Contains("/botfather/bot/42", populated);
    }

    [Theory]
    [InlineData(0, "#ff885e", "#ff516a")]
    [InlineData(1, "#ffcd6a", "#ffa85c")]
    [InlineData(2, "#82b1ff", "#665fff")]
    [InlineData(3, "#a0de7e", "#54cb68")]
    [InlineData(4, "#53edd6", "#28c9b7")]
    [InlineData(5, "#72d5fd", "#2a9ef1")]
    [InlineData(6, "#e0a2f3", "#d669ed")]
    public void Avatar_uses_first_and_last_initial_and_cycles_by_id(int remainder, string top, string bottom)
    {
        var avatar = MiniApp.Avatar(42 + remainder, "  альфа middle beta  ");
        Assert.Equal(avatar, MiniApp.Avatar(49 + remainder, "  альфа middle beta  "));
        var svg = XElement.Parse(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(avatar.Split(',')[1])));
        var ns = svg.Name.Namespace;
        Assert.Equal("160", svg.Attribute("width")!.Value);
        Assert.Equal("160", svg.Attribute("height")!.Value);
        Assert.Equal("АB", svg.Element(ns + "text")!.Value);
        Assert.Equal(new[] { top, bottom }, svg.Descendants(ns + "stop").Select(stop => stop.Attribute("stop-color")!.Value));
    }

    [Fact]
    public void Card_renders_the_token_only_inside_the_spoiler()
    {
        var data = JsonSerializer.SerializeToElement(new { id = 123, username = "sample_bot", name = "{TOKEN}" });
        var page = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IValueHttpResult>(
            MiniApp.Render(Pages(), "card", data, "", "", "sample<&"));
        var result = JsonSerializer.SerializeToElement(page.Value);
        var html = result.GetProperty("h").GetString()!;
        Assert.Contains("""<div class="tm-api-token"><div class="js-spoiler">sample&lt;&amp;</div></div>""", html);
        Assert.Equal(2, html.Split("sample&lt;").Length);
        Assert.DoesNotContain("sample<", result.GetProperty("s").ToString());
    }

    [Fact]
    public void Profile_page_binds_only_profile_data_and_encodes_it_once()
    {
        var data = JsonSerializer.SerializeToElement(new { id = 123, username = "sample_bot", name = "Sample",
            about = "\"<&", description = "Test\nWelcome", profileLanguages = new[] { "de", "ru" }, privateField = "unrelated" });
        var page = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IValueHttpResult>(
            MiniApp.Render(Pages(), "profile", data, "ru", ""));
        var response = JsonSerializer.SerializeToElement(page.Value);
        Assert.Equal("ru", response.GetProperty("s").GetProperty("lang").GetString());
        var html = response.GetProperty("h").GetString()!;
        Assert.DoesNotContain("unrelated", html);
        var encoded = html.Split("data-fields=\"")[1].Split('"')[0];
        var fields = JsonSerializer.Deserialize<JsonElement>(System.Net.WebUtility.HtmlDecode(encoded));
        Assert.Equal("\"<&", fields.GetProperty("about").GetString());
        Assert.Equal("Test\nWelcome", fields.GetProperty("description").GetString());
        Assert.Equal(new[] { "de", "ru" }, fields.GetProperty("profileLanguages").Deserialize<string[]>());
    }

    [RequiresMongoDbFact]
    public async Task Profile_languages_are_unique_sorted_and_limited_to_the_selected_bot()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var info = mongo.Database.GetCollection<BsonDocument>("bot_info");
        await info.InsertManyAsync(new[] { "ru", "", "de", "ru", "EN", "es\n", "abc", "0a" }
            .Select(lang => new BsonDocument { { "BotId", 123L }, { "LangCode", lang } }));
        await info.InsertOneAsync(new BsonDocument { { "BotId", 456L }, { "LangCode", "fr" } });
        Assert.Equal(new[] { "de", "ru" }, await BotFatherBotService.LoadProfileLanguagesAsync(info, 123));
        Assert.Empty(await BotFatherBotService.LoadProfileLanguagesAsync(info, 789));
    }

    [RequiresMongoDbFact]
    public async Task Owner_without_bots_gets_empty_list_even_when_other_owners_have_bots()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var limits = new Mock<IPremiumLimitResolver>(MockBehavior.Strict);
        limits.Setup(l => l.GetLimitAsync(456, PremiumLimit.BotsCreate)).ReturnsAsync(20);
        var service = new BotFatherBotService(Mock.Of<IMessageAppService>(), mongo.Database, null!, null!, null!, null!,
            limits.Object, null!, null!, null!, null!, null!, null!, null!, null!, null!, NullLogger<BotFatherBotService>.Instance);
        await mongo.Database.GetCollection<BsonDocument>("botfather-bot-state").InsertOneAsync(
            new BsonDocument { { "BotUserId", 600000000123L }, { "OwnerId", 999L }, { "Username", "other_bot" } });
        var data = JsonSerializer.Deserialize<JsonElement>(await service.ManageAsync(456, new("list")));
        Assert.Equal(20, data.GetProperty("limit").GetInt32());
        Assert.Empty(data.GetProperty("bots").EnumerateArray());
        Assert.DoesNotContain("other_bot", MiniApp.HomeHtml(Pages(), data));
    }

    [Fact]
    public void Bot_templates_encode_untrusted_fields_without_interpreting_nested_placeholders()
    {
        var bot = JsonSerializer.SerializeToElement(new { id = 42, name = "<b>{ID}</b>", username = "a\"b" });
        var result = MiniApp.FillTemplate("{ID}|{NAME}|{USERNAME}|{AVATAR}", bot);
        Assert.StartsWith("42|&lt;b&gt;{ID}&lt;/b&gt;|a&quot;b|data:image/svg+xml;base64,", result);
    }

    [Theory]
    [InlineData("btfnu", "true", "manage", false)]
    [InlineData("btfnu", "0", "manage", true)]
    [InlineData("btfrm", "true", "topics", true)]
    [InlineData("grps", "0", "groups", false)]
    [InlineData("grd", "true", "guard", true)]
    [InlineData("grd", "0", "guard", false)]
    [InlineData("gst", "true", "guest", true)]
    [InlineData("sor", "true", "sameOrigin", true)]
    [InlineData("sor", "0", "sameOrigin", false)]
    public void Web_settings_map_bot_flags(string field, string value, string action, bool enabled)
    {
        var form = new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "changeSettings", ["bid"] = "1234", [$"settings[{field}]"] = value
        });
        Assert.Equal(new BotFatherCommand(action, 1234, Enabled: enabled), MiniApp.ParseAction(form));
    }

    [Fact]
    public void Ephemeral_flag_survives_rename_and_reorder_until_cleared()
    {
        var fields = new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "setCommand", ["bid"] = "123", ["command"] = "help", ["description"] = "Help",
            ["scopes[]"] = "chats", ["ephemeral"] = "true"
        });
        var parsed = MiniApp.ParseAction(fields)!;
        Assert.True(parsed.Enabled);
        var entries = BotFatherBotService.ChangeWebCommands([], parsed.Value, "", false, parsed.Enabled)!;
        entries = BotFatherBotService.ChangeWebCommands(entries, "ask - Ask", "help", false)!;
        entries = BotFatherBotService.ChangeWebCommands(entries, "ask", "", true)!;
        Assert.True(BotCommandScopeHelper.ToCommand(entries[0].AsBsonDocument).Ephemeral);
        entries = BotFatherBotService.ChangeWebCommands(entries, "ask - Public", "ask", false, false)!;
        Assert.False(BotCommandScopeHelper.ToCommand(entries[0].AsBsonDocument).Ephemeral);
    }

    [Theory]
    [InlineData("https://guard.example.org/start", true)]
    [InlineData("https://user@example.org", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("http://guard.example.org", false)]
    public void Guard_only_launches_https(string url, bool accepted) =>
        Assert.Equal(accepted, BotGuardService.ValidUrl(url));

    [Fact]
    public void Inline_feedback_wire_values_are_sampling_denominators()
    {
        foreach (var rate in new[] { 0, 1, 10, 100, 1000 })
        {
            var form = new Microsoft.AspNetCore.Http.FormCollection(new()
            {
                ["method"] = "changeSettings", ["bid"] = "1234", ["settings[infdb]"] = rate.ToString()
            });
            Assert.Equal(new BotFatherCommand("feedback", 1234, rate.ToString()), MiniApp.ParseAction(form));
            Assert.Equal(rate, InlineFeedback.Denominator(new BsonDocument("InlineFeedback", (double)rate)));
            Assert.Equal(rate, InlineFeedback.Denominator(new BsonDocument("InlineFeedback", (long)rate)));
        }
        Assert.Equal(0, InlineFeedback.Denominator(null));
        Assert.Equal(0, InlineFeedback.Denominator(new BsonDocument("InlineFeedback", 1.5)));
        Assert.True(WebViewSessionStore.RestrictsOrigin(new BsonDocument("SameOrigin", "false")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("inline")]
    [InlineData("auto")]
    public void Callback_modes_preserve_explicit_off(string mode)
    {
        var form = new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "changeSettings", ["bid"] = "1234", ["settings[cbm]"] = mode
        });
        Assert.Equal(new BotFatherCommand("callbackMode", 1234, mode), MiniApp.ParseAction(form));
    }

    [Fact]
    public void Unsupported_web_actions_cannot_revoke_tokens_or_implicitly_clear_fields()
    {
        foreach (var method in new[] { "revokeAccessToken", "requestDeleteBot", "changeSettings", "updateBotProfile", "updateMainApp" })
            Assert.Null(MiniApp.ParseAction(new Microsoft.AspNetCore.Http.FormCollection(new()
            {
                ["method"] = method, ["bid"] = "1234", ["settings[grps]"] = "unexpected"
            })));
    }

    [Fact]
    public void Command_edits_validate_names_and_preserve_existing_descriptions_and_order()
    {
        var rows = BotFatherBotService.ParseWebCommands("one - First\ntwo - Second")!;
        Assert.Null(BotFatherBotService.ChangeWebCommands(rows, "one - Duplicate", "", false));
        Assert.Null(BotFatherBotService.ChangeWebCommands(rows, "one - Replaced", "missing", false));
        Assert.Null(BotFatherBotService.ChangeWebCommands(rows, "one,one", "", true));
        Assert.Null(BotFatherBotService.ChangeWebCommands(rows, "missing", "", true));
        var edited = BotFatherBotService.ChangeWebCommands(rows, "three - Third", "one", false)!;
        var ordered = BotFatherBotService.ChangeWebCommands(edited, "two,three", "", true)!;
        Assert.Equal("Second", ordered[0]["Description"].AsString);
        Assert.Equal("three", ordered[1]["Command"].AsString);
        Assert.Equal("one", rows[0]["Command"].AsString);
    }

    [Fact]
    public void Direct_link_form_preserves_large_ids_and_requires_all_metadata()
    {
        const string id = "9007199254740993";
        var fields = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["method"] = "setApp", ["type"] = "app", ["bid"] = "1234", ["game_id"] = id,
            ["title"] = "Sample", ["webview_url"] = "https://example.org/"
        };
        BotFatherCommand? Parse() => MiniApp.ParseAction(new Microsoft.AspNetCore.Http.FormCollection(fields));
        Assert.Null(Parse());
        fields["desc"] = "Details";
        Assert.Equal(new BotFatherCommand("updateApp", 1234, Extra: id,
            App: new("Sample", "Details", "https://example.org/", "")), Parse());
        fields["app_pic"] = "unsupported";
        Assert.Null(Parse());
        fields.Remove("app_pic");
        fields["delete"] = "true";
        Assert.Equal(new BotFatherCommand("deleteAppById", 1234, Extra: id), Parse());
        fields["type"] = "game";
        Assert.Null(Parse());
        fields.Remove("webview_url");
        Assert.Equal(new BotFatherCommand("deleteGame", 1234, Extra: id), Parse());
        fields.Remove("delete");
        Assert.Equal("updateGame", Parse()!.Action);
        fields.Remove("game_id");
        Assert.Null(Parse());
        fields["app_pic"] = Guid.NewGuid().ToString("N");
        Assert.Equal("newGame", Parse()!.Action);
        Assert.Equal(fields["app_pic"].ToString(), Parse()!.App!.Picture);
        fields["webview_url"] = "https://example.org/";
        fields["type"] = "app";
        fields["game_id"] = "0";
        Assert.Null(Parse());
    }

    [Fact]
    public void Icon_preview_extracts_only_the_path_and_round_trips_the_wire_format()
    {
        const string path = "M269.9 74.7c78.4 0 141.9 63.5 141.9 141.9V355.7L1-7.5Z M0 0H512V512Z";
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 512 512'><path fill='blue' d='{path}'/></svg>"));
        var normalized = MiniApp.ReadIcon(input);
        Assert.Equal("M269.9,74.7c78.4,0,141.9,63.5,141.9,141.9V355.7L1,-7.5ZM0,0H512V512z", normalized);
        var bytes = BotLaunchIcon.Encode(normalized!);
        Assert.Equal(normalized, BotLaunchIcon.Decode(bytes));
        var settings = BotLaunchColors.ToAppSettings(new BsonDocument("LaunchIcon", new BsonBinaryData(bytes!)));
        Assert.Equal(1, settings!.CalculateFlags());
        Assert.Equal(bytes, settings.PlaceholderPath!.Value.ToArray());
        Assert.Equal("M0,0L5,-1z", BotLaunchIcon.Decode([0, 128, 203, 5, 255, 65]));
    }

    [Theory]
    [InlineData("<svg viewBox='0 0 128 128'><path d='M1 1L4 4z'/></svg>")]
    [InlineData("<svg viewBox='0 0 512 512'><path d='M1 1L4 4z'/><path d='M0 0L2 2z'/></svg>")]
    [InlineData("<svg viewBox='0 0 512 512'><path d='M1 1L4 4z'/><script/></svg>")]
    [InlineData("<svg viewBox='0 0 512 512'><path d='M1 1L4 4z garbage'/></svg>")]
    [InlineData("<svg viewBox='0 0 512 512'><path d='M1 1C2 3 4z'/></svg>")]
    [InlineData("<svg viewBox='0 0 512 512'><path d='M1 1L9e99 4Z'/></svg>")]
    [InlineData("<!DOCTYPE svg><svg width='512' height='512'><path d='M1 1L4 4z'/></svg>")]
    public void Icon_preview_rejects_wrong_sizes_and_invalid_geometry(string markup)
    {
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(markup));
        Assert.Null(MiniApp.ReadIcon(input));
    }

    [RequiresMongoDbFact]
    public async Task Bot_usernames_use_the_owner_and_only_publish_valid_aggregate_edits()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long id = 600000000123, owner = 456;
        await mongo.Database.GetCollection<BsonDocument>("botfather-bot-state").InsertOneAsync(
            new BsonDocument { { "BotUserId", id }, { "OwnerId", owner }, { "Username", "sample_bot" }, { "Name", "Sample" } });
        var db = new Mock<IDatabase>();
        db.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(db.Object);
        var bus = new RecordingCommandBus();
        var queries = new Mock<IQueryProcessor>();
        var user = new Mock<IUserReadModel>();
        user.SetupGet(u => u.UserId).Returns(id);
        user.SetupGet(u => u.Bot).Returns(true);
        user.SetupGet(u => u.Id).Returns($"user-{id}");
        queries.Setup(q => q.ProcessAsync(new GetUserByIdQuery(id), It.IsAny<CancellationToken>())).ReturnsAsync(user.Object);
        var service = new BotFatherBotService(Mock.Of<IMessageAppService>(), mongo.Database, redis.Object, bus, queries.Object, null!,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, NullLogger<BotFatherBotService>.Instance);
        var get = new BotFatherCommand("get", id, Extra: "usernames");
        var toggle = MiniApp.ParseAction(new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "toggleBotUsername", ["bid"] = id.ToString(), ["username"] = "hidden", ["active"] = "1"
        }))!;
        var reorder = MiniApp.ParseAction(new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "reorderBotUsernames", ["bid"] = id.ToString(), ["order[]"] = new[] { "second", "sample_bot" }
        }))!;
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, get));
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, toggle));
        var page = JsonSerializer.Deserialize<JsonElement>(await service.ManageAsync(owner, get));
        Assert.Equal("sample_bot", page.GetProperty("usernames")[0].GetProperty("username").GetString());
        var names = new List<UsernameInfo>
        {
            new() { Username = "sample_bot", Active = true, Editable = true },
            new() { Username = "hidden" }
        };
        user.SetupGet(u => u.Usernames).Returns(names);
        Assert.Equal("error:USERNAME_EDIT_UNAVAILABLE", await service.ManageAsync(owner, toggle));
        user.SetupGet(u => u.Id).Returns(UserId.Create(id).Value);
        Assert.Equal("error:USERNAME_INVALID", await service.ManageAsync(owner, toggle with { Value = "sample_bot", Enabled = false }));
        Assert.Equal("error:ORDER_INVALID", await service.ManageAsync(owner, reorder));
        Assert.Empty(bus.Published);
        names.Insert(1, new UsernameInfo { Username = "second", Active = true });
        await service.ManageAsync(owner, reorder);
        await service.ManageAsync(owner, toggle);
        var changes = bus.Published.Cast<SetUsernamesCommand>().ToArray();
        Assert.Equal(2, changes.Length);
        Assert.Equal(new[] { "second", "sample_bot", "hidden" }, changes[0].Usernames.Select(n => n.Username));
        Assert.False(changes[0].Usernames.Last().Active);
        Assert.True(changes[1].Usernames.Last().Active);
        Assert.All(changes, change => Assert.Equal(UserId.Create(id), change.AggregateId));
    }

    [Theory]
    [InlineData("users", "Users", "")]
    [InlineData("chats,users", "Chats", "Users")]
    [InlineData("users,chatadmins", "Users", "ChatAdmins")]
    [InlineData("chatadmins,chats", "ChatAdmins", "Chats")]
    [InlineData("users,chatadmins,chats", "Default", "")]
    [InlineData("users,users", null, null)]
    [InlineData("invalid,chats", null, null)]
    [InlineData("", null, null)]
    public void Command_form_maps_distinct_scopes(string selected, string? scope, string? second)
    {
        var form = new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "setCommand", ["bid"] = "123", ["command"] = "help", ["description"] = "Help",
            ["lang_code"] = "ru", ["scopes[]"] = selected.Split(',', StringSplitOptions.RemoveEmptyEntries)
        });
        var parsed = MiniApp.ParseAction(form);
        if (scope == null) Assert.Null(parsed);
        else Assert.Equal(new BotFatherCommand(second == "" ? "setCommand" : "addCommandToScopes",
            123, "help - Help", second!, "ru", scope), parsed);
    }

    [RequiresMongoDbFact]
    public async Task Reordering_a_localization_preserves_other_scopes_and_languages()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long id = 600000000123, owner = 456;
        var state = mongo.Database.GetCollection<BsonDocument>("botfather-bot-state");
        await state.InsertOneAsync(new BsonDocument { { "BotUserId", id }, { "OwnerId", owner } });
        var db = new Mock<IDatabase>();
        db.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(db.Object);
        var service = new BotFatherBotService(Mock.Of<IMessageAppService>(), mongo.Database, redis.Object, null!, null!, null!,
            null!, Mock.Of<IReadModelCacheHelper<IUserReadModel>>(), null!, null!, null!, null!, null!, null!, Mock.Of<IEventBus>(), null!, NullLogger<BotFatherBotService>.Instance);
        var commands = mongo.Database.GetCollection<BsonDocument>("bot_commands");
        foreach (var (scope, lang) in new[] { ("Default", "ru"), ("Users", "ru"), ("Users", "") })
        {
            Assert.DoesNotContain("error:", await service.ManageAsync(owner, new("commands", id,
                "start - Welcome\nhelp - Support", Language: lang, Scope: scope)));
        }
        var lists = await BotFatherBotService.LoadCommandListsAsync(commands, id);
        Assert.Equal(3, lists.Count);
        Assert.All(lists, list => Assert.False(list.Contains("Commands")));
        Assert.Empty(await BotFatherBotService.LoadCommandListsAsync(commands, id + 1));
        var form = new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["bid"] = id.ToString(), ["method"] = "reorderCommands", ["lang_code"] = "ru", ["scope"] = "Users", ["commands[]"] = "help"
        });
        var edit = MiniApp.ParseAction(form)!;
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, edit));
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, edit));
        var saved = await commands.Find(new BsonDocument("BotId", id)).ToListAsync();
        Assert.Equal(3, saved.Count);
        var changed = Assert.Single(saved.Where(row => row["Commands"].AsBsonArray.Count == 1));
        Assert.Equal("TBotCommandScopeUsers", changed["ScopeType"].AsString);
        Assert.Equal("ru", changed["LangCode"].AsString);
        Assert.Equal("help", changed["Commands"][0]["Command"].AsString);
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, edit with { Value = "" }));
        Assert.Equal(2, (await BotFatherBotService.LoadCommandListsAsync(commands, id)).Count);
    }

    [RequiresMongoDbFact]
    public async Task Create_checks_both_scopes_before_adding_to_existing_and_new_lists()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long id = 600000000123, owner = 456;
        await mongo.Database.GetCollection<BsonDocument>("botfather-bot-state")
            .InsertOneAsync(new BsonDocument { { "BotUserId", id }, { "OwnerId", owner } });
        var db = new Mock<IDatabase>();
        db.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(db.Object);
        var service = new BotFatherBotService(Mock.Of<IMessageAppService>(), mongo.Database, redis.Object, null!, null!, null!,
            null!, Mock.Of<IReadModelCacheHelper<IUserReadModel>>(), null!, null!, null!, null!, null!, null!, Mock.Of<IEventBus>(), null!, NullLogger<BotFatherBotService>.Instance);
        var commands = mongo.Database.GetCollection<BsonDocument>("bot_commands");
        var pair = new BotFatherCommand("addCommandToScopes", id, "help - Help", "Chats", "RU", "Users", Enabled: true);
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, new("commands", id, "start - Start", Language: "ru", Scope: "Chats")));
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, pair));
        Assert.Equal("error:SCOPE_INVALID", await service.ManageAsync(owner, pair with { Extra = "Default" }));
        Assert.Equal("error:BOT_COMMAND_INVALID", await service.ManageAsync(owner, pair with { Value = "start - Conflict" }));
        Assert.Single(await commands.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, pair));
        var rows = await commands.Find(FilterDefinition<BsonDocument>.Empty).SortBy(d => d["ScopeType"]).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal("start", rows[0]["Commands"][0]["Command"].AsString);
        Assert.Single(rows[1]["Commands"].AsBsonArray);
        Assert.All(rows, row =>
        {
            Assert.Equal("ru", row["LangCode"].AsString);
            Assert.Equal("help", row["Commands"].AsBsonArray.Last()["Command"].AsString);
            Assert.True(BotCommandScopeHelper.ToCommand(row["Commands"].AsBsonArray.Last().AsBsonDocument).Ephemeral);
        });
    }

    [RequiresMongoDbFact]
    public async Task Splash_icon_survives_color_edits_until_explicitly_removed()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long id = 600000000123, owner = 456;
        var state = mongo.Database.GetCollection<BsonDocument>("botfather-bot-state");
        await state.InsertOneAsync(new BsonDocument { { "BotUserId", id }, { "OwnerId", owner } });
        var db = new Mock<IDatabase>();
        db.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(db.Object);
        var service = new BotFatherBotService(Mock.Of<IMessageAppService>(), mongo.Database, redis.Object, null!, null!, null!,
            null!, Mock.Of<IReadModelCacheHelper<IUserReadModel>>(), null!, null!, null!, null!, null!, null!, Mock.Of<IEventBus>(), null!, NullLogger<BotFatherBotService>.Instance);
        var info = mongo.Database.GetCollection<BsonDocument>("bot_info");
        Task<BsonDocument> Load() => info.Find(new BsonDocument("BotId", id)).SingleAsync();
        var save = new BotFatherCommand("splashscreen", id, ",,,", "M0,0L512,512z", Enabled: true);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, save));
        Assert.Equal("error:ICON_INVALID", await service.ManageAsync(owner, save with { Extra = "unrecognized" }));
        Assert.Equal(0, await info.CountDocumentsAsync(new BsonDocument()));
        await service.ManageAsync(owner, save);
        Assert.Equal(save.Extra, BotLaunchIcon.Decode(BotLaunchColors.ReadIcon(await Load())));
        await service.ManageAsync(owner, new("splashscreen", id, "#ff0000,,,"));
        Assert.Equal(3, BotLaunchColors.ToAppSettings(await Load())!.CalculateFlags());
        await service.ManageAsync(owner, save with { Extra = "" });
        Assert.Null(BotLaunchColors.ToAppSettings(await Load()));
    }

    [Fact]
    public void Launch_colors_preserve_black_and_can_be_cleared()
    {
        Assert.True(BotLaunchColors.TryParse("#000000,#FFFFFF,,#1245ab", out var colors));
        var doc = new BsonDocument("LaunchColors", colors);
        var settings = BotLaunchColors.ToAppSettings(doc)!;
        Assert.Equal(0, settings.BackgroundColor);
        Assert.Equal(0xffffff, settings.BackgroundDarkColor);
        Assert.Null(settings.HeaderColor);
        Assert.Equal(0x1245ab, settings.HeaderDarkColor);
        Assert.Equal("#000000", BotLaunchColors.Read(doc)["bg_color"]);
        Assert.True(BotLaunchColors.TryParse(",,,", out var empty));
        Assert.Null(BotLaunchColors.ToAppSettings(new BsonDocument("LaunchColors", empty)));
        Assert.False(BotLaunchColors.TryParse("#fff,,,", out _));
        Assert.False(BotLaunchColors.TryParse("#12345g,,,", out _));
    }

    [RequiresMongoDbFact]
    public async Task Access_selection_is_scoped_to_owner_and_bot_and_cannot_be_replayed()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long bot = 600000000123, owner = 456, friend = 457;
        const long father = MyTelegramConsts.BotFatherUserId;
        var state = mongo.Database.GetCollection<BsonDocument>("botfather-bot-state");
        foreach (var id in new[] { bot, bot + 1 })
            await state.InsertOneAsync(new BsonDocument { ["BotUserId"] = id, ["OwnerId"] = owner, ["AccessRestricted"] = true });
        var db = new Mock<IDatabase>();
        db.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(db.Object);
        var picker = new BotRequestedButtonStore(mongo.Database);
        var service = new BotFatherBotService(Mock.Of<IMessageAppService>(), mongo.Database, redis.Object, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, NullLogger<BotFatherBotService>.Instance, requestedButtons: picker);
        var access = new BotCommunication(mongo.Database, redis.Object);
        var select = new BotFatherCommand("requestBotAccessUsers", bot);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(friend, select));
        await access.CheckAccessAsync(bot, owner);
        await Assert.ThrowsAsync<RpcException>(() => access.CheckAccessAsync(bot, friend));
        var response = JsonSerializer.Deserialize<JsonElement>(await service.ManageAsync(owner, select));
        var key = response.GetProperty("webapp_req_id").GetString()!;
        Assert.Null(await picker.GetAsync(father, friend, key));
        var button = await picker.GetAsync(father, owner, key);
        Assert.Equal(10, button!.MaxQuantity);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(new GetUserByIdQuery(father), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(x => x.UserId == father && x.Bot));
        var users = new Mock<IUserAppService>();
        users.Setup(x => x.GetListAsync(It.IsAny<List<long>>())).ReturnsAsync([Mock.Of<IUserReadModel>(x => x.UserId == friend)]);
        var handler = new MyTelegram.Messenger.Handlers.LatestLayer.Messages.SendBotRequestedPeerHandler(
            queries.Object, new PeerHelper(), Mock.Of<IAccessHashHelper2>(), users.Object, null!, mongo.Database,
            picker, new Mock<IEventBus>(MockBehavior.Strict).Object);
        var input = Mock.Of<IRequestInput>(x => x.UserId == owner);
        var send = new MyTelegram.Schema.Messages.RequestSendBotRequestedPeer
        {
            Peer = new TInputPeerUser { UserId = father }, WebappReqId = key, ButtonId = button.ButtonId,
            RequestedPeers = [new TInputPeerUser { UserId = friend }]
        };
        await handler.HandleAsync(input, send);
        await access.CheckAccessAsync(bot, friend);
        await Assert.ThrowsAsync<RpcException>(() => access.CheckAccessAsync(bot + 1, friend));
        await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(input, send));
        await service.ManageAsync(owner, new("access_clear", bot, Enabled: true));
        await Assert.ThrowsAsync<RpcException>(() => access.CheckAccessAsync(bot, friend));
        await service.ManageAsync(owner, new("access", bot, Enabled: false));
        await access.CheckAccessAsync(bot, friend);
    }

    [RequiresMongoDbFact]
    public async Task Portal_accepts_signed_multipart_and_streams_the_staged_preview()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("botfather-mini-app").InsertOneAsync(new BsonDocument
        {
            { "_id", MyTelegramConsts.BotFatherUserId }, { "Url", "https://botfather.test/" }, { "SigningKey", Key }
        });
        var values = new Dictionary<RedisKey, RedisValue>();
        var cache = new Mock<IDatabase>();
        cache.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, TimeSpan?, bool, When, CommandFlags>((k, v, _, _, _, _) => values[k] = v).ReturnsAsync(true);
        cache.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags _) => values.GetValueOrDefault(k));
        cache.Setup(d => d.StringGetDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey k, CommandFlags _) => values.Remove(k, out var v) ? v : RedisValue.Null);
        var redis = Mock.Of<IConnectionMultiplexer>(r => r.GetDatabase(-1, null) == cache.Object);
        var media = new BotFatherWebMedia(redis, Mock.Of<IStoredFileStorage>(), Mock.Of<IVideoTranscoder>(),
            Mock.Of<IGifDocumentPublisher>(), Mock.Of<IFileReferenceHelper>(), Mock.Of<ICommandBus>(), NullLogger<BotFatherWebMedia>.Instance);
        var bus = new Mock<IEventBus>();
        var waiter = new Mock<PortalWaiter>();
        string? result = null;
        bus.Setup(b => b.PublishAsync(It.IsAny<BotFatherWebRequest>(), null))
            .Returns(async (BotFatherWebRequest request, string? _) =>
            {
                Assert.Equal(456789012345, request.OwnerId);
                Assert.Equal("uploadMedia", request.Command.Action);
                result = await media.StageAsync(request.OwnerId, request.Command.Value, request.Command.Extra);
            });
        waiter.Setup(w => w.WaitForResultAsync(It.IsAny<Guid>(), It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan>()))
            .Returns(async (Guid _, Func<Task> send, CancellationToken _, TimeSpan _) => { await send(); return result; });
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration["App:BotFatherDomain"] = "botfather.test";
        builder.Services.AddSingleton(mongo.Database).AddSingleton(redis).AddSingleton(bus.Object).AddSingleton(waiter.Object);
        await using var portal = builder.Build();
        MiniApp.MapBotFather(portal);
        portal.Urls.Add("http://127.0.0.1:0");
        await portal.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(portal.Urls.Single()) };
        client.DefaultRequestHeaders.Host = "botfather.test";
        client.DefaultRequestHeaders.Add("Origin", "https://botfather.test");
        async Task<HttpResponseMessage> UploadAsync(byte[] bytes)
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent("uploadMedia"), "method" },
                { new StringContent("game_pic"), "target" },
                { new ByteArrayContent(bytes), "file", "cover.jpg" }
            };
            return await client.PostAsync("/botfather/api", form);
        }
        using var image = new Image<Rgb24>(640, 360);
        using var buffer = new MemoryStream();
        image.SaveAsJpeg(buffer);
        using var denied = await UploadAsync(buffer.ToArray());
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Empty(values);
        client.DefaultRequestHeaders.Add("X-Telegram-Init-Data", Signed(timestamp: DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        using var bad = await UploadAsync([1, 2, 3]);
        Assert.Equal("""{"error":"File format not supported"}""", await bad.Content.ReadAsStringAsync());
        using var saved = await UploadAsync(buffer.ToArray());
        saved.EnsureSuccessStatusCode();
        var picture = JsonSerializer.Deserialize<JsonElement>(await saved.Content.ReadAsStringAsync()).GetProperty("media");
        var url = picture.GetProperty("src").GetString();
        using var preview = await client.GetAsync(url);
        Assert.Equal("image/jpeg", preview.Content.Headers.ContentType?.MediaType);
        var bytes = await preview.Content.ReadAsByteArrayAsync();
        Assert.Equal(await media.ResolveAsync(456789012345, "game_pic", picture.GetProperty("photo_id").GetString()!), bytes);
        Assert.Equal(640, Image.Identify(bytes).Width);
        values.Clear();
        using var expired = await client.GetAsync(url);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, expired.StatusCode);
    }

    private static FfmpegLocator Ffmpeg() => new(Microsoft.Extensions.Options.Options.Create(
        new MyTelegramMessengerServerOptions()), NullLogger<FfmpegLocator>.Instance);

    private sealed class RequiresMediaToolsFactAttribute : FactAttribute
    {
        public RequiresMediaToolsFactAttribute()
        {
            if (!EmbeddedMongoServer.MongoAvailable || !Ffmpeg().IsAvailable)
                Skip = "Requires mongod, ffmpeg and ffprobe.";
        }
    }

    [RequiresMediaToolsFact]
    public async Task Animated_cover_round_trips_as_silent_video_with_still_preview()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var monitor = Mock.Of<Microsoft.Extensions.Options.IOptionsMonitor<MyTelegramMessengerServerOptions>>(
            o => o.CurrentValue == new MyTelegramMessengerServerOptions());
        var video = new VideoTranscoder(monitor, Ffmpeg(), NullLogger<VideoTranscoder>.Instance);
        var mapper = new Mock<IObjectMapper>();
        mapper.Setup(x => x.Map<IDocumentReadModel, TDocument>(It.IsAny<IDocumentReadModel>()))
            .Returns((IDocumentReadModel row) => new TDocument
            {
                Id = row.DocumentId, Size = row.Size, MimeType = row.MimeType, FileReference = row.FileReference,
                Attributes = new TVector<IDocumentAttribute>(row.Attributes2 ?? [])
            });
        var storage = new Mock<IStoredFileStorage>();
        var bodies = new Dictionary<(long, string?), byte[]>();
        storage.Setup(x => x.UploadFileAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Returns(async (long id, string path, CancellationToken ct, string? type) => { bodies[(id, type)] = await File.ReadAllBytesAsync(path, ct); });
        var publisher = new GifDocumentPublisher(mongo.Database, storage.Object,
            new GifDocumentReader(mongo.Database, mapper.Object), video, NullLogger<GifDocumentPublisher>.Instance);
        var cache = new Mock<IDatabase>();
        var redis = Mock.Of<IConnectionMultiplexer>(r => r.GetDatabase(-1, null) == cache.Object);
        var media = new BotFatherWebMedia(redis, storage.Object, video, publisher, Mock.Of<IFileReferenceHelper>(),
            Mock.Of<ICommandBus>(), NullLogger<BotFatherWebMedia>.Instance);
        using var gif = new Image<Rgba32>(320, 180, new Rgba32(40, 100, 180));
        using var other = new Image<Rgba32>(320, 180, new Rgba32(210, 30, 10));
        gif.Frames.AddFrame(other.Frames.RootFrame);
        foreach (var frame in gif.Frames) frame.Metadata.GetGifMetadata().FrameDelay = 50;
        using var buffer = new MemoryStream();
        gif.SaveAsGif(buffer);
        var key = Guid.NewGuid().ToString("N");
        const long owner = 456;
        cache.Setup(d => d.StringGetDeleteAsync(BotFatherUpload.Input(owner, key), It.IsAny<CommandFlags>())).ReturnsAsync(buffer.ToArray());
        byte[]? mp4 = null;
        cache.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, TimeSpan?, bool, When, CommandFlags>((k, v, _, _, _, _) =>
            {
                if (k.ToString().StartsWith("botfather:preview:")) Assert.Equal(buffer.ToArray(), (byte[]?)v);
                else mp4 = (byte[]?)v;
            }).ReturnsAsync(true);
        Assert.Equal("error:File format not supported", await media.StageAsync(owner, "bot_userpic", key));
        Assert.DoesNotContain("error:", await media.StageAsync(owner, "welcome_msg_pic", key));
        Assert.NotNull(mp4);
        Assert.True(mp4.AsSpan(4, 4).SequenceEqual("ftyp"u8));
        var result = await media.PublishAsync(owner, mp4, "welcome_msg_pic");
        Assert.NotNull(result);
        Assert.True(BotAppMediaValidator.IsValidDescriptionAnimation(result.Animation));
        Assert.Equal(mp4, bodies[(result.Gif!.Id, null)]);
        var thumb = Image.Identify(bodies[(result.Gif.Id, "m")]);
        Assert.Equal((320, 180), (thumb.Width, thumb.Height));
    }

    [RequiresMongoDbFact]
    public async Task Web_app_is_owner_bound_and_published_only_on_save()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var state = mongo.Database.GetCollection<BsonDocument>("botfather-bot-state");
        const long botId = 600000000123, owner = 456;
        await state.InsertOneAsync(new BsonDocument { { "BotUserId", botId }, { "OwnerId", owner }, { "Username", "sample_bot" } });
        var values = new Dictionary<RedisKey, RedisValue>();
        var db = new Mock<IDatabase>();
        db.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        db.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, TimeSpan?, bool, When, CommandFlags>((key, value, _, _, _, _) => values[key] = value).ReturnsAsync(true);
        db.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, CommandFlags _) => values.GetValueOrDefault(key));
        db.Setup(d => d.StringGetDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, CommandFlags _) => values.Remove(key, out var value) ? value : RedisValue.Null);
        db.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey[] keys, CommandFlags _) => keys.LongCount(key => values.Remove(key)));
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(db.Object);
        var limiter = new Mock<IBotBroadcastLimiter>(MockBehavior.Strict);
        limiter.Setup(l => l.ReadMonthlyActiveUsersAsync(botId)).ReturnsAsync(2);
        var files = new Dictionary<(long, string?), byte[]>();
        var storage = new Mock<IStoredFileStorage>();
        storage.Setup(x => x.UploadFileAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Returns(async (long id, string path, CancellationToken ct, string? type) => { files[(id, type)] = await File.ReadAllBytesAsync(path, ct); });
        storage.Setup(x => x.DownloadToFileAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (long id, string path, string? type, CancellationToken ct) =>
            {
                if (!files.TryGetValue((id, type), out var bytes)) return false;
                await File.WriteAllBytesAsync(path, bytes, ct);
                return true;
            });
        var references = new Mock<IFileReferenceHelper>();
        references.Setup(x => x.Create(AccessHashType.Photo, It.IsAny<long>())).Returns(new byte[20]);
        var bus = new Mock<ICommandBus>();
        bus.Setup(x => x.PublishAsync(It.IsAny<CreatePhotoCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IExecutionResult>(result => result.IsSuccess));
        var media = new BotFatherWebMedia(redis.Object, storage.Object, Mock.Of<IVideoTranscoder>(),
            Mock.Of<IGifDocumentPublisher>(), references.Object, bus.Object, NullLogger<BotFatherWebMedia>.Instance);
        const long recipient = 12345678;
        var query = new Mock<IQueryProcessor>();
        query.Setup(q => q.ProcessAsync(new GetUserNameByNameQuery("example"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserNameReadModel>(u => u.PeerType == PeerType.User && u.PeerId == recipient));
        var limits = new Mock<IPremiumLimitResolver>();
        limits.Setup(l => l.GetLimitAsync(recipient, PremiumLimit.BotsCreate)).ReturnsAsync(20);
        var service = new BotFatherBotService(Mock.Of<IMessageAppService>(), mongo.Database, redis.Object, bus.Object, query.Object, null!,
            limits.Object, Mock.Of<IReadModelCacheHelper<IUserReadModel>>(), null!, null!, null!, null!, null!, limiter.Object,
            Mock.Of<IEventBus>(), null!, NullLogger<BotFatherBotService>.Instance, webMedia: media);

        async Task<string> StageAsync(string target, int width, int height)
        {
            using var image = new Image<Rgb24>(width, height, new Rgb24(50, 100, 200));
            using var buffer = new MemoryStream();
            image.SaveAsPng(buffer);
            var id = Guid.NewGuid().ToString("N");
            values[BotFatherUpload.Input(owner, id)] = buffer.ToArray();
            var command = new BotFatherCommand("uploadMedia", Value: target, Extra: id);
            Assert.Equal("error:File is empty", await service.ManageAsync(owner + 1, command));
            var result = await service.ManageAsync(owner, command);
            if (result.StartsWith("error:")) return result;
            var picture = JsonSerializer.Deserialize<JsonElement>(result).GetProperty("media");
            Assert.Equal(id, picture.GetProperty("photo_id").GetString());
            var src = picture.GetProperty("src").GetString()!;
            Assert.StartsWith("/botfather/media/", src);
            Assert.DoesNotContain(id, src);
            var preview = (byte[])values[BotFatherUpload.Preview(src.Split('/').Last())]!;
            Assert.Equal(width, Image.Identify(preview).Width);
            Assert.Equal(height, Image.Identify(preview).Height);
            Assert.Null(await media.ResolveAsync(owner + 1, target, id));
            Assert.Equal("error:File is empty", await service.ManageAsync(owner, command));
            return id;
        }
        await mongo.Database.GetCollection<BsonDocument>("eventflow-userreadmodel").InsertOneAsync(
            new BsonDocument { ["UserId"] = recipient, ["FirstName"] = "Example" });
        var search = MiniApp.ParseAction(new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "checkTransferRecipient", ["bid"] = botId.ToString(), ["username"] = "@Example"
        }))!;
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, search));
        Assert.Contains("interacted", await service.ManageAsync(owner, search));
        await mongo.Database.GetCollection<BsonDocument>("eventflow-dialogreadmodel").InsertOneAsync(
            new BsonDocument { ["OwnerId"] = recipient, ["ToPeerId"] = botId });
        var transfer = MiniApp.ParseAction(new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["method"] = "requestTransferBot", ["bid"] = botId.ToString(), ["recipient_id"] = recipient.ToString()
        }))!;
        Assert.StartsWith("error:", await service.ManageAsync(owner, transfer));
        var candidate = JsonSerializer.Deserialize<JsonElement>(await service.ManageAsync(owner, search));
        Assert.Equal(recipient, candidate.GetProperty("id").GetInt64());
        Assert.StartsWith("error:", await service.ManageAsync(owner, transfer with { Value = "999" }));
        var link = JsonSerializer.Deserialize<JsonElement>(await service.ManageAsync(owner, transfer)).GetProperty("open").GetString()!;
        Assert.StartsWith("https://t.me/BotFather?start=transferweb_", link);
        var transferKey = link.Split('_').Last();
        Assert.Null(await service.TakeTransferAsync(owner + 1, transferKey));
        var confirmation = await service.TakeTransferAsync(owner, transferKey);
        Assert.Equal(recipient, confirmation!.Value.Recipient);
        Assert.Equal(botId, confirmation.Value.Bot["BotUserId"].ToInt64());
        Assert.Equal(owner, confirmation.Value.Bot["OwnerId"].ToInt64());
        Assert.Null(await service.TakeTransferAsync(owner, transferKey));

        var store = new WebViewSessionStore(mongo.Database, Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions()));
        Assert.True((await store.GetLaunchSettingsAsync(botId)).SameOrigin);
        var guard = new BotFatherCommand("guard", botId, Enabled: true);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, guard));
        Assert.Equal("error:BOT_SETTINGS_INVALID", await service.ManageAsync(owner, guard with { Enabled = null }));
        var wire = new TUser { Id = botId, Bot = true };
        foreach (var value in new[] { true, false })
        {
            Assert.DoesNotContain("error:", await service.ManageAsync(owner, guard with { Enabled = value }));
            await BotForumSettings.ApplyAsync(mongo.Database, [wire]);
            Assert.Equal(value, wire.BotGuard);
        }
        var restriction = new BotFatherCommand("sameOrigin", botId, Enabled: false);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, restriction));
        Assert.Equal("error:BOT_SETTINGS_INVALID", await service.ManageAsync(owner, restriction with { Enabled = null }));
        await service.ManageAsync(owner, restriction);
        Assert.False((await store.GetLaunchSettingsAsync(botId)).SameOrigin);
        var feedback = new BotFatherCommand("feedback", botId, "100");
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, feedback));
        await service.ManageAsync(owner, feedback);
        Assert.Equal("error:BOT_SETTINGS_INVALID", await service.ManageAsync(owner, feedback with { Value = "2" }));
        Assert.Equal(100, InlineFeedback.Denominator(await state.Find(new BsonDocument("BotUserId", botId)).SingleAsync()));
        Assert.False(await InlineFeedback.ShouldNotifyAsync(mongo.Database, botId));
        var callback = new BotFatherCommand("callbackMode", botId, "auto");
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(owner + 1, callback));
        Assert.Equal("error:BOT_SETTINGS_INVALID", await service.ManageAsync(owner, callback with { Value = "invalid" }));
        foreach (var mode in new[] { "auto", "inline", "" })
        {
            Assert.DoesNotContain("error:", await service.ManageAsync(owner, callback with { Value = mode }));
            var snapshot = await state.Find(new BsonDocument("BotUserId", botId)).SingleAsync();
            Assert.Equal(mode, snapshot.GetValue("InlineCallbackMode", "").AsString);
            Assert.Equal(100, InlineFeedback.Denominator(snapshot));
        }
        Assert.False((await store.GetLaunchSettingsAsync(botId)).SameOrigin);
        await service.ManageAsync(owner, restriction with { Enabled = true });
        Assert.True((await store.GetLaunchSettingsAsync(botId)).SameOrigin);
        var details = JsonSerializer.Deserialize<JsonElement>(await service.ManageAsync(owner, new("broadcastInfo", botId)));
        Assert.Equal(2, details.GetProperty("monthly").GetInt32());
        Assert.Equal(BotBroadcastLimiter.MinStarsBalance, details.GetProperty("requiredStars").GetInt64());
        Assert.Equal(0.1m, details.GetProperty("price").GetDecimal());
        Assert.StartsWith("error:", await service.ManageAsync(owner, new("paid", botId, Enabled: true)));
        var apps = mongo.Database.GetCollection<BsonDocument>("bot_apps");
        Assert.Equal("error:Invalid photo dimensions", await StageAsync("bot_userpic", 640, 360));
        var picture = await StageAsync("game_pic", 640, 360);
        Assert.Null(await media.ResolveAsync(owner, "welcome_msg_pic", picture));
        var draft = new BotFatherAppDraft("Test", "Description", "https://example.org/", "demo", picture);
        var request = new BotFatherCommand("newApp", botId, App: draft);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(999, request));
        Assert.Equal("error:APP_SHORT_NAME_INVALID", await service.ManageAsync(owner, request with { App = draft with { ShortName = "bad!" } }));
        Assert.Equal("error:Unable to save photo", await service.ManageAsync(owner,
            request with { App = draft with { Picture = Guid.NewGuid().ToString("N") } }));
        Assert.Empty(files);
        Assert.False(await apps.Find(new BsonDocument()).AnyAsync());
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, request));
        var original = await apps.Find(new BsonDocument()).SingleAsync();
        Assert.Equal(draft.Url, original["url"].AsString);
        Assert.Equal("error:APP_NAME_OCCUPIED", await service.ManageAsync(owner, request));
        await apps.InsertOneAsync(new BsonDocument { { "bot_id", botId + 1 }, { "app_id", 987 }, { "short_name", "demo" }, { "title", "Other" } });
        var edit = new BotFatherCommand("appWrite", botId, Extra: "demo", Enabled: true);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(999, edit));
        Assert.Equal("error:APP_INVALID", await service.ManageAsync(owner, edit with { Extra = "other" }));
        Assert.Equal("error:BOT_SETTINGS_INVALID", await service.ManageAsync(owner, edit with { Enabled = null }));
        await service.ManageAsync(owner, edit);
        await service.ManageAsync(owner, edit with { Action = "appSettings" });
        var updated = await apps.Find(new BsonDocument("bot_id", botId)).SingleAsync();
        Assert.True(updated["request_write_access"].AsBoolean && updated["has_settings"].AsBoolean);
        var app = Assert.IsType<TBotApp>(new BotAppStore(mongo.Database).ToBotApp(updated));
        Assert.Equal(draft.Title, app.Title);
        Assert.Equal(draft.Description, app.Description);
        var photo = Assert.IsType<TPhoto>(app.Photo);
        Assert.NotEqual(0, photo.Id);
        Assert.NotEmpty(files[(photo.Id, null)]);
        Assert.NotEmpty(files[(photo.Id, "m")]);
        Assert.NotEmpty(files[(photo.Id, "x")]);
        Assert.NotEqual(original["hash"].ToInt64(), app.Hash);
        Assert.NotEqual(0, app.Hash);
        var metadata = new BotFatherAppDraft(" New title ", "Edited", "https://example.org/new", "ignored");
        var save = new BotFatherCommand("updateApp", botId, Extra: app.Id.ToString(), App: metadata);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(999, save));
        Assert.Equal("error:APP_INVALID", await service.ManageAsync(owner, save with { Extra = "987" }));
        Assert.Equal("error:URL_INVALID", await service.ManageAsync(owner, save with { App = metadata with { Url = "http://example.org" } }));
        Assert.Equal(updated, await apps.Find(new BsonDocument("bot_id", botId)).SingleAsync());
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, save));
        var saved = await apps.Find(new BsonDocument("bot_id", botId)).SingleAsync();
        Assert.Equal("New title", saved["title"].AsString);
        Assert.Equal(metadata.Description, saved["description"].AsString);
        Assert.Equal(metadata.Url, saved["url"].AsString);
        Assert.Equal(draft.ShortName, saved["short_name"].AsString);
        Assert.NotEqual(app.Hash, saved["hash"].ToInt64());
        Assert.True(saved["request_write_access"].AsBoolean && saved["has_settings"].AsBoolean);
        await mongo.Database.GetCollection<BsonDocument>("eventflow-userreadmodel").InsertOneAsync(new BsonDocument("UserId", botId));
        var reopened = JsonSerializer.Deserialize<JsonElement>(await service.ManageAsync(owner, new("get", botId, "demo", "appcreate")));
        Assert.StartsWith("/botfather/media/", reopened.GetProperty("app").GetProperty("preview").GetString());
        var avatar = await StageAsync("bot_userpic", 800, 800);
        var welcome = await StageAsync("welcome_msg_pic", 640, 360);
        var profile = new BotFatherProfile("Sample", "About", "Welcome", avatar, welcome);
        var update = new BotFatherCommand("profile", botId, Profile: profile);
        Assert.Equal("error:PROFILE_INVALID", await service.ManageAsync(owner, update with { Language = "fr" }));
        Assert.Equal("error:Unable to save photo", await service.ManageAsync(owner, update with { Profile = profile with { WelcomePicture = avatar } }));
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, update));
        async Task<JsonElement> ProfileAsync() => JsonSerializer.Deserialize<JsonElement>(
            await service.ManageAsync(owner, new("get", botId, Extra: "profile")));
        var first = await ProfileAsync();
        Assert.StartsWith("/botfather/media/", first.GetProperty("avatar").GetString());
        Assert.StartsWith("/botfather/media/", first.GetProperty("welcomePicture").GetString());
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, update with { Profile = profile with { Userpic = "", WelcomePicture = "0" } }));
        var cleared = await ProfileAsync();
        Assert.Null(cleared.GetProperty("welcomePicture").GetString());
        Assert.Equal(first.GetProperty("avatar").GetString(), cleared.GetProperty("avatar").GetString());
        var remove = new BotFatherCommand("deleteAppById", botId, Extra: save.Extra);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(999, remove));
        Assert.Equal("error:APP_INVALID", await service.ManageAsync(owner, remove with { Extra = "987" }));
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, remove));
        Assert.Equal("error:APP_INVALID", await service.ManageAsync(owner, remove));
        Assert.Equal("Other", (await apps.Find(new BsonDocument()).SingleAsync())["title"].AsString);

        var games = mongo.Database.GetCollection<BsonDocument>("bot_games");
        var gameDraft = draft with { Url = "", Picture = await StageAsync("game_pic", 640, 360) };
        var gameRequest = new BotFatherCommand("newGame", botId, App: gameDraft);
        Assert.Equal("error:BOT_INLINE_DISABLED", await service.ManageAsync(owner, gameRequest));
        await state.UpdateOneAsync(new BsonDocument("BotUserId", botId), Builders<BsonDocument>.Update.Set("InlineEnabled", true));
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(999, gameRequest));
        Assert.False(await games.Find(new BsonDocument()).AnyAsync());
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, gameRequest));
        var game = await games.Find(new BsonDocument()).SingleAsync();
        Assert.Equal(botId, game["bot_id"].ToInt64());
        Assert.NotEqual(0, game["access_hash"].ToInt64());
        var photoBytes = new ReadOnlyMemory<byte>(game["photo"].AsBsonBinaryData.Bytes);
        var gamePhoto = Assert.IsType<TPhoto>(photoBytes.Read<IPhoto>());
        Assert.NotEqual(photo.Id, gamePhoto.Id);
        Assert.NotEmpty(files[(gamePhoto.Id, "x")]);
        Assert.Equal("error:APP_NAME_OCCUPIED", await service.ManageAsync(owner, gameRequest));
        var gameId = game["id"].ToInt64().ToString();
        var editGame = new BotFatherCommand("updateGame", botId, Extra: gameId, App: gameDraft with { Title = "Edited", Picture = "" });
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(999, editGame));
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, editGame));
        Assert.Equal("Edited", (await games.Find(new BsonDocument()).SingleAsync())["title"].AsString);
        var deleteGame = new BotFatherCommand("deleteGame", botId, Extra: gameId);
        Assert.Equal("error:BOT_INVALID", await service.ManageAsync(999, deleteGame));
        Assert.DoesNotContain("error:", await service.ManageAsync(owner, deleteGame));
        Assert.False(await games.Find(new BsonDocument()).AnyAsync());
    }

    [Theory]
    [InlineData("https://example.org/privacy", true)]
    [InlineData("http://example.org", true)]
    [InlineData("/privacy", false)]
    [InlineData("file:///privacy", false)]
    public void Policy_accepts_web_addresses_only(string value, bool valid) => Assert.Equal(valid, BotFatherBotService.IsPolicyUrl(value));

    [Theory]
    [InlineData(false, false, true, false, true, "/start@ExampleBot", false)]
    [InlineData(true, false, false, true, false, "/start@ExampleBot", true)]
    [InlineData(false, true, false, true, false, "/start@examplebot", true)]
    [InlineData(true, false, false, true, false, "/start@ExampleBotExtra", false)]
    [InlineData(true, false, false, true, true, "hello", true)]
    [InlineData(false, true, true, true, false, "hello", true)]
    [InlineData(false, true, false, false, false, "hello", true)]
    [InlineData(false, true, false, true, false, "hello", false)]
    public void Group_delivery_checks_both_modes_and_the_exact_target(bool sender, bool recipient, bool admin,
        bool privacy, bool reply, string message, bool expected) =>
        Assert.Equal(expected, BotCommunication.Receives(sender, recipient, admin, privacy, reply, message, "examplebot"));

    [Fact]
    public void Guest_mentions_require_valid_utf16_entities_and_preserve_order()
    {
        var names = GuestChatService.Mentions("😀 @ABot @abot @bBot", [
            new TMessageEntityMention { Offset = 3, Length = 5 }, new TMessageEntityMention { Offset = 9, Length = 5 },
            new TMessageEntityMention { Offset = 15, Length = 5 }, new TMessageEntityMention { Offset = int.MaxValue, Length = 6 }]);
        Assert.Equal(new[] { "abot", "bbot" }, names);
    }

    [RequiresMongoDbFact]
    public async Task Settings_are_owner_scoped_and_optional_flags_survive_partial_updates()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var state = mongo.Database.GetCollection<BsonDocument>("botfather-bot-state");
        await state.InsertOneAsync(new BsonDocument { { "BotUserId", 123L }, { "OwnerId", 456L }, { "InlineEnabled", true } });
        await BotForumSettings.SetAsync(mongo.Database, 456, 123, true, null, null, true, true, true, true);
        await BotForumSettings.SetAsync(mongo.Database, 456, 123, null, null, true);
        await Assert.ThrowsAnyAsync<Exception>(() => BotForumSettings.SetAsync(mongo.Database, 999, 123, false, null, null, false));
        var user = new TUser { Id = 123, Bot = true };
        await BotForumSettings.ApplyAsync(mongo.Database, [user]);
        Assert.True(user.BotForumView && user.BotForumSidebar && user.BotGuestchat && user.BotInlineGeo && user.BotCanManageBots);
        Assert.Contains(123L, await new BotCommunication(mongo.Database, null!).EnabledAsync([123, 456]));
    }

    [Theory]
    [InlineData(1, 0, true, 0, 850000000)]
    [InlineData(10, 0, true, 8, 500000000)]
    [InlineData(10, 1, true, 7, 500000000)]
    [InlineData(10, 0, false, 10, 0)]
    [InlineData(20, 0, true, 17, 0)]
    public void Invoice_fee_is_exact(long gross, long affiliate, bool topics, long amount, int nanos) =>
        Assert.Equal((amount, nanos), BotInvoicePaymentService.NetSale(gross, affiliate, topics));

    [RequiresMongoDbFact]
    public async Task Concurrent_credits_carry_nanos_and_preserve_a_legacy_wallet()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, 42, 2);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(index => StarsBalanceHelper.CreditSaleAsync(mongo.Database, 42, 0, 850000000)));
        var balance = await StarsBalanceHelper.GetAmountAsync(mongo.Database, 42);
        Assert.Equal((10L, 500000000), (balance.Amount, balance.Nanos));
        Assert.True(await StarsBalanceHelper.TryDebitAsync(mongo.Database, 42, 10));
        Assert.Equal(500000000, (await StarsBalanceHelper.GetAmountAsync(mongo.Database, 42)).Nanos);
    }

    private static string Signed(string user = "{\"id\":456789012345}", long timestamp = Now)
    {
        var fields = new Dictionary<string, string> { ["user"] = user, ["auth_date"] = timestamp.ToString(), ["start_param"] = "one+two & three" };
        return string.Join('&', fields.Select(field => $"{field.Key}={Uri.EscapeDataString(field.Value)}")) +
               "&hash=" + WebAppInitDataBuilder.ComputeHash(fields, Key);
    }

    [Fact]
    public void Only_a_fresh_signed_launch_identifies_the_owner()
    {
        var data = Signed();
        Assert.Equal(456789012345L, MiniApp.Validate(data, Key, Now));
        Assert.Null(MiniApp.Validate(data, Key, Now + 601));
        Assert.Null(MiniApp.Validate(data, Key, Now - 31));
        Assert.Null(MiniApp.Validate(data, Key + "other", Now));
        Assert.Null(MiniApp.Validate(data.Replace("456789012345", "123"), Key, Now));
        Assert.Null(MiniApp.Validate(data + "&user=1", Key, Now));
        Assert.Null(MiniApp.Validate(data + "&hash=0", Key, Now));
        Assert.Null(MiniApp.Validate(Signed("{\"id\":0}"), Key, Now));
        Assert.Null(MiniApp.Validate(Signed("invalid"), Key, Now));
    }

    [Fact]
    public async Task BotFather_only_signs_its_own_origin()
    {
        var store = new WebViewSessionStore(null!, Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { BotFatherDomain = "bots.example.org" }));
        const long bot = MyTelegramConsts.BotFatherUserId;
        Assert.Equal("https://bots.example.org/", await store.ResolveBotUrlAsync(bot));
        Assert.Null(await store.ResolveBotUrlAsync(bot, "https://elsewhere.example.org/"));
        Assert.Null(await store.ResolveBotUrlAsync(bot, "https://bots.example.org/#test"));
        Assert.Null(await store.ResolveBotUrlAsync(bot, shortName: "other"));
    }

    [Fact]
    public void Commands_validate_before_replacing_a_scope()
    {
        Assert.Empty(BotFatherBotService.ParseWebCommands("")!);
        Assert.Equal(2, BotFatherBotService.ParseWebCommands("/Start - Hello\nhelp - Help")!.Count);
        Assert.Null(BotFatherBotService.ParseWebCommands("start - Hello\n/Start - Duplicate"));
        Assert.Null(BotFatherBotService.ParseWebCommands("missing description"));
        Assert.Null(BotFatherBotService.ParseWebCommands(string.Join('\n', Enumerable.Range(0, 101).Select(index => $"cmd{index} - Test"))));
    }
}
