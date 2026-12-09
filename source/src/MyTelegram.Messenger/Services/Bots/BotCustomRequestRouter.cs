using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Dispatches <c>bots.sendCustomRequest</c> calls to supported server-side bot custom methods and
/// rejects unknown methods with <c>400 METHOD_INVALID</c>.
/// See https://corefork.telegram.org/method/bots.sendCustomRequest
/// </summary>
public interface IBotCustomRequestRouter
{
    Task<string> ExecuteAsync(
        IRequestInput input,
        IUserReadModel botUser,
        string customMethod,
        JsonElement parameters);
}

public sealed class BotCustomRequestRouter(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IChannelAppService channelAppService) : IBotCustomRequestRouter, ITransientDependency
{
    private const long BotApiSupergroupOffset = -1000000000000L;

    public async Task<string> ExecuteAsync(
        IRequestInput input,
        IUserReadModel botUser,
        string customMethod,
        JsonElement parameters)
    {
        var method = customMethod.Trim();
        return method.ToLowerInvariant() switch
        {
            "getme" => ExecuteGetMe(botUser),
            "getchat" => await ExecuteGetChatAsync(parameters),
            "getbotcommands" or "getmycommands" => await ExecuteGetBotCommandsAsync(botUser.UserId, parameters),
            "getmyname" => await ExecuteGetMyNameAsync(botUser, parameters),
            "getmydescription" => await ExecuteGetMyDescriptionAsync(botUser.UserId, parameters),
            "getmyshortdescription" => await ExecuteGetMyShortDescriptionAsync(botUser, parameters),
            "getchatmenubutton" => await ExecuteGetChatMenuButtonAsync(botUser.UserId, parameters),
            "getmydefaultadministratorrights" => await ExecuteGetDefaultAdminRightsAsync(botUser.UserId, parameters),
            "getmystarbalance" => await ExecuteGetMyStarBalanceAsync(botUser.UserId),
            "getbusinessconnection" => await ExecuteGetBusinessConnectionAsync(botUser.UserId, parameters),
            _ => ThrowMethodInvalid()
        };
    }

    private static string ThrowMethodInvalid()
    {
        RpcErrors.RpcErrors400.MethodInvalid.ThrowRpcError();
        return string.Empty;
    }

    private static string ExecuteGetMe(IUserReadModel botUser)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = botUser.UserId,
            ["is_bot"] = true,
            ["first_name"] = botUser.FirstName ?? string.Empty,
            ["can_join_groups"] = !botUser.BotNochats,
            ["can_read_all_group_messages"] = !botUser.BotPrivacyMode,
            ["supports_inline_queries"] = !string.IsNullOrEmpty(botUser.BotInlinePlaceholder),
            ["can_connect_to_business"] = botUser.BotBusiness,
            ["has_main_web_app"] = botUser.BotHasMainApp
        };

        if (!string.IsNullOrEmpty(botUser.LastName))
        {
            payload["last_name"] = botUser.LastName;
        }

        if (!string.IsNullOrEmpty(botUser.UserName))
        {
            payload["username"] = botUser.UserName;
        }

        return JsonSerializer.Serialize(payload);
    }

    private async Task<string> ExecuteGetChatAsync(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("chat_id", out var chatIdElement))
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        long? numericId = null;
        string? username = null;

        if (chatIdElement.ValueKind == JsonValueKind.Number && chatIdElement.TryGetInt64(out var parsedId))
        {
            numericId = parsedId;
        }
        else if (chatIdElement.ValueKind == JsonValueKind.String)
        {
            var raw = chatIdElement.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
            }

            if (long.TryParse(raw, out var strId))
            {
                numericId = strId;
            }
            else
            {
                username = raw!.TrimStart('@');
            }
        }
        else
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        if (username != null)
        {
            var usernameReadModel = await queryProcessor.ProcessAsync(
                new GetUserNameByNameQuery(username.ToLowerInvariant()));
            if (usernameReadModel == null)
            {
                RpcErrors.RpcErrors400.UsernameNotOccupied.ThrowRpcError();
                return "{}";
            }

            if (usernameReadModel.PeerType == PeerType.Channel)
            {
                var ch = await channelAppService.GetAsync(usernameReadModel.PeerId);
                if (ch == null || ch.IsDeleted)
                {
                    RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
                }

                return SerializeChannelChat(ch!);
            }

            if (usernameReadModel.PeerType == PeerType.User)
            {
                var u = await userAppService.GetAsync(usernameReadModel.PeerId);
                if (u == null || u.IsDeleted == true)
                {
                    RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
                }

                return SerializeUserChat(u!);
            }
        }

        var id = numericId!.Value;
        if (id < BotApiSupergroupOffset)
        {
            // Bot API channel/supergroup format: -100<channelId>
            var channelId = BotApiSupergroupOffset - id;
            var ch = await channelAppService.GetAsync(channelId);
            if (ch != null && !ch.IsDeleted)
            {
                return SerializeChannelChat(ch);
            }
        }
        else if (id < 0)
        {
            var legacyChatId = -id;
            var ch = await channelAppService.GetAsync(legacyChatId);
            if (ch != null && !ch.IsDeleted)
            {
                return SerializeChannelChat(ch);
            }
        }
        else
        {
            var user = await userAppService.GetAsync(id);
            if (user != null && user.IsDeleted != true)
            {
                return SerializeUserChat(user);
            }

            var channel = await channelAppService.GetAsync(id);
            if (channel != null && !channel.IsDeleted)
            {
                return SerializeChannelChat(channel);
            }
        }

        RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        return "{}";
    }

    private static string SerializeUserChat(IUserReadModel user)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = user.UserId,
            ["type"] = "private",
            ["first_name"] = user.FirstName ?? string.Empty
        };
        if (!string.IsNullOrEmpty(user.LastName))
        {
            payload["last_name"] = user.LastName;
        }

        if (!string.IsNullOrEmpty(user.UserName))
        {
            payload["username"] = user.UserName;
        }

        if (!string.IsNullOrEmpty(user.About))
        {
            payload["bio"] = user.About;
        }

        return JsonSerializer.Serialize(payload);
    }

    private static string SerializeChannelChat(IChannelReadModel channel)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = channel.ChannelId,
            ["type"] = channel.Broadcast ? "channel" : "supergroup",
            ["title"] = channel.Title ?? string.Empty
        };
        if (!string.IsNullOrEmpty(channel.UserName))
        {
            payload["username"] = channel.UserName;
        }

        if (!string.IsNullOrEmpty(channel.About))
        {
            payload["description"] = channel.About;
        }

        return JsonSerializer.Serialize(payload);
    }

    private async Task<string> ExecuteGetBotCommandsAsync(long botUserId, JsonElement parameters)
    {
        var langCode = TryGetString(parameters, "language_code") ?? TryGetString(parameters, "lang_code") ?? string.Empty;
        langCode = langCode.Trim().ToLowerInvariant();

        var scopeType = nameof(TBotCommandScopeDefault);
        long? peerId = null;
        long? scopeUserId = null;

        if (parameters.TryGetProperty("scope", out var scopeEl) && scopeEl.ValueKind == JsonValueKind.Object)
        {
            var typeStr = TryGetString(scopeEl, "type")?.Trim().ToLowerInvariant();
            switch (typeStr)
            {
                case null or "" or "default":
                    scopeType = nameof(TBotCommandScopeDefault);
                    break;
                case "all_private_chats":
                    scopeType = nameof(TBotCommandScopeUsers);
                    break;
                case "all_group_chats":
                    scopeType = nameof(TBotCommandScopeChats);
                    break;
                case "all_chat_administrators":
                    scopeType = nameof(TBotCommandScopeChatAdmins);
                    break;
                case "chat":
                    scopeType = nameof(TBotCommandScopePeer);
                    peerId = TryGetInt64(scopeEl, "chat_id");
                    break;
                case "chat_administrators":
                    scopeType = nameof(TBotCommandScopePeerAdmins);
                    peerId = TryGetInt64(scopeEl, "chat_id");
                    break;
                case "chat_member":
                    scopeType = nameof(TBotCommandScopePeerUser);
                    peerId = TryGetInt64(scopeEl, "chat_id");
                    scopeUserId = TryGetInt64(scopeEl, "user_id");
                    break;
                default:
                    RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
                    break;
            }
        }

        var filter = BotCommandScopeHelper.BuildFilter(botUserId, scopeType, peerId, scopeUserId, langCode);
        var doc = await mongoDatabase.GetCollection<BsonDocument>("bot_commands")
            .Find(filter)
            .FirstOrDefaultAsync();

        var commands = new List<Dictionary<string, string>>();
        if (doc != null && doc.TryGetValue("Commands", out var arr) && arr.IsBsonArray)
        {
            foreach (var item in arr.AsBsonArray)
            {
                if (item.IsBsonDocument)
                {
                    var cmdDoc = item.AsBsonDocument;
                    commands.Add(new Dictionary<string, string>
                    {
                        ["command"] = cmdDoc.GetValue("Command", string.Empty).AsString,
                        ["description"] = cmdDoc.GetValue("Description", string.Empty).AsString
                    });
                }
            }
        }

        return JsonSerializer.Serialize(commands);
    }

    private async Task<string> ExecuteGetMyNameAsync(IUserReadModel botUser, JsonElement parameters)
    {
        var langCode = (TryGetString(parameters, "language_code") ?? string.Empty).Trim().ToLowerInvariant();
        var doc = await FindBotInfoAsync(botUser.UserId, langCode);
        var name = doc != null && doc.TryGetValue("Name", out var val) && val.IsString
            ? val.AsString
            : (string.IsNullOrEmpty(langCode) ? botUser.FirstName ?? string.Empty : string.Empty);

        return JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = name });
    }

    private async Task<string> ExecuteGetMyDescriptionAsync(long botUserId, JsonElement parameters)
    {
        var langCode = (TryGetString(parameters, "language_code") ?? string.Empty).Trim().ToLowerInvariant();
        var doc = await FindBotInfoAsync(botUserId, langCode);
        var description = doc != null && doc.TryGetValue("Description", out var val) && val.IsString
            ? val.AsString
            : string.Empty;

        return JsonSerializer.Serialize(new Dictionary<string, string> { ["description"] = description });
    }

    private async Task<string> ExecuteGetMyShortDescriptionAsync(IUserReadModel botUser, JsonElement parameters)
    {
        var langCode = (TryGetString(parameters, "language_code") ?? string.Empty).Trim().ToLowerInvariant();
        var doc = await FindBotInfoAsync(botUser.UserId, langCode);
        var about = doc != null && doc.TryGetValue("About", out var val) && val.IsString
            ? val.AsString
            : (string.IsNullOrEmpty(langCode) ? botUser.About ?? string.Empty : string.Empty);

        return JsonSerializer.Serialize(new Dictionary<string, string> { ["short_description"] = about });
    }

    private async Task<string> ExecuteGetChatMenuButtonAsync(long botUserId, JsonElement parameters)
    {
        var targetUserId = TryGetInt64(parameters, "chat_id") ?? TryGetInt64(parameters, "user_id");
        var collection = mongoDatabase.GetCollection<BsonDocument>("bot_menu_buttons");

        BsonDocument? doc = null;
        if (targetUserId.HasValue)
        {
            doc = await collection.Find(
                Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                Builders<BsonDocument>.Filter.Eq("UserId", targetUserId.Value)).FirstOrDefaultAsync();
        }

        doc ??= await collection.Find(
            Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
            Builders<BsonDocument>.Filter.Eq("UserId", BsonNull.Value)).FirstOrDefaultAsync();

        if (doc != null && doc.TryGetValue("Button", out var btnVal) && btnVal.IsBsonDocument)
        {
            var btn = btnVal.AsBsonDocument;
            var type = btn.GetValue("Type", string.Empty).AsString;
            if (type == nameof(TBotMenuButton))
            {
                return JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["type"] = "web_app",
                    ["text"] = btn.GetValue("Text", string.Empty).AsString,
                    ["web_app"] = new Dictionary<string, string>
                    {
                        ["url"] = btn.GetValue("Url", string.Empty).AsString
                    }
                });
            }

            if (type == nameof(TBotMenuButtonCommands))
            {
                return JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "commands" });
            }
        }

        return JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "default" });
    }

    private async Task<string> ExecuteGetDefaultAdminRightsAsync(long botUserId, JsonElement parameters)
    {
        var forChannels = parameters.TryGetProperty("for_channels", out var fc) && fc.ValueKind == JsonValueKind.True;
        var rights = await BotDefaultAdminRights.GetAsync(
            mongoDatabase,
            botUserId,
            forChannels ? BotDefaultAdminRights.Broadcast : BotDefaultAdminRights.Group);

        var r = rights as TChatAdminRights;
        var payload = new Dictionary<string, bool>
        {
            ["is_anonymous"] = r?.Anonymous ?? false,
            ["can_manage_chat"] = r != null,
            ["can_delete_messages"] = r?.DeleteMessages ?? false,
            ["can_manage_video_chats"] = r?.ManageCall ?? false,
            ["can_restrict_members"] = r?.BanUsers ?? false,
            ["can_promote_members"] = r?.AddAdmins ?? false,
            ["can_change_info"] = r?.ChangeInfo ?? false,
            ["can_invite_users"] = r?.InviteUsers ?? false,
            ["can_post_stories"] = r?.PostStories ?? false,
            ["can_edit_stories"] = r?.EditStories ?? false,
            ["can_delete_stories"] = r?.DeleteStories ?? false,
            ["can_post_messages"] = r?.PostMessages ?? false,
            ["can_edit_messages"] = r?.EditMessages ?? false,
            ["can_pin_messages"] = r?.PinMessages ?? false,
            ["can_manage_topics"] = r?.ManageTopics ?? false
        };

        return JsonSerializer.Serialize(payload);
    }

    private async Task<string> ExecuteGetMyStarBalanceAsync(long botUserId)
    {
        var amount = await StarsBalanceHelper.GetBalanceAsync(mongoDatabase, botUserId);
        return JsonSerializer.Serialize(new Dictionary<string, long>
        {
            ["amount"] = amount,
            ["nanostar_amount"] = 0
        });
    }

    private async Task<string> ExecuteGetBusinessConnectionAsync(long botUserId, JsonElement parameters)
    {
        var connectionId = TryGetString(parameters, "business_connection_id");
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            RpcErrors.RpcErrors400.BusinessConnectionInvalid.ThrowRpcError();
        }

        var doc = await mongoDatabase.GetCollection<BsonDocument>("connected_business_bots")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.Eq("ConnectionId", connectionId))
            .FirstOrDefaultAsync();

        if (doc == null)
        {
            RpcErrors.RpcErrors400.BusinessConnectionInvalid.ThrowRpcError();
            return "{}";
        }

        var userId = doc["UserId"].ToInt64();
        var date = doc.Contains("Date") ? doc["Date"].ToInt32() : 0;
        var payload = new Dictionary<string, object?>
        {
            ["id"] = connectionId,
            ["user_chat_id"] = userId,
            ["date"] = date,
            ["is_enabled"] = true
        };

        return JsonSerializer.Serialize(payload);
    }

    private Task<BsonDocument?> FindBotInfoAsync(long botUserId, string langCode)
    {
        return mongoDatabase.GetCollection<BsonDocument>("bot_info")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.Eq("LangCode", langCode))
            .FirstOrDefaultAsync();
    }

    private static string? TryGetString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static long? TryGetInt64(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out var strNum))
        {
            return strNum;
        }

        return null;
    }
}
