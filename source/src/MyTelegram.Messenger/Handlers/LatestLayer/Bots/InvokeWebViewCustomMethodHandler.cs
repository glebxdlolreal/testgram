using System.Text;
using System.Text.Json;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;
/// <summary>
/// Send a custom request from a <a href="https://corefork.telegram.org/api/bots/webapps">mini bot app</a>, triggered by a <a href="https://corefork.telegram.org/api/web-events#web-app-invoke-custom-method">web_app_invoke_custom_method event »</a>.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// 400 DATA_JSON_INVALID The provided JSON data is invalid.
/// 400 METHOD_INVALID The specified method is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.invokeWebViewCustomMethod"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class InvokeWebViewCustomMethodHandler(
    IBotWriteAccessService botWriteAccessService,
    IBotCloudStorageService cloudStorageService,
    IBotRequestedContactStore requestedContactStore,
    IWebViewSessionStore webViewSessionStore) : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestInvokeWebViewCustomMethod, MyTelegram.Schema.IDataJSON>
{
    protected override async Task<MyTelegram.Schema.IDataJSON> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestInvokeWebViewCustomMethod obj)
    {
        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        if (string.IsNullOrWhiteSpace(obj.CustomMethod))
        {
            RpcErrors.RpcErrors400.MethodInvalid.ThrowRpcError();
        }

        var rawJson = (obj.Params as TDataJSON)?.Data;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
        }

        JsonDocument jsonDoc;
        try
        {
            jsonDoc = JsonDocument.Parse(rawJson!);
        }
        catch (JsonException)
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            return null!;
        }

        using (jsonDoc)
        {
            if (jsonDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            }

            var root = jsonDoc.RootElement;
            var botId = botReadModel.UserId;

            switch (obj.CustomMethod)
            {
                case "saveStorageValue":
                {
                    if (!root.TryGetProperty("key", out var keyProp) || keyProp.ValueKind != JsonValueKind.String)
                    {
                        RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
                    }

                    string? val = null;
                    if (root.TryGetProperty("value", out var valProp))
                    {
                        if (valProp.ValueKind == JsonValueKind.String)
                        {
                            val = valProp.GetString();
                        }
                        else if (valProp.ValueKind != JsonValueKind.Null)
                        {
                            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
                        }
                    }

                    await cloudStorageService.SaveValueAsync(botId, input.UserId, keyProp.GetString()!, val);
                    return new TDataJSON { Data = "true" };
                }

                case "getStorageValues":
                {
                    var keys = ReadStringArrayOrThrow(root, "keys");
                    var values = await cloudStorageService.GetValuesAsync(botId, input.UserId, keys);
                    return new TDataJSON { Data = SerializeStringDictionary(values) };
                }

                case "deleteStorageValues":
                {
                    var keys = ReadStringArrayOrThrow(root, "keys");
                    await cloudStorageService.DeleteValuesAsync(botId, input.UserId, keys);
                    return new TDataJSON { Data = "true" };
                }

                case "getStorageKeys":
                {
                    var keys = await cloudStorageService.GetKeysAsync(botId, input.UserId);
                    return new TDataJSON { Data = SerializeStringArray(keys) };
                }

                case "getRequestedContact":
                {
                    var snapshot = await requestedContactStore.GetValidAsync(botId, input.UserId, CurrentDate);
                    if (snapshot == null)
                    {
                        return new TDataJSON { Data = "\"\"" };
                    }

                    var botToken = await webViewSessionStore.GetBotTokenAsync(botId);
                    var payload = WebAppInitDataBuilder.BuildRequestedContactPayload(
                        snapshot.PhoneNumber,
                        snapshot.FirstName,
                        snapshot.LastName,
                        snapshot.UserId,
                        snapshot.AuthDate,
                        botToken);
                    return new TDataJSON { Data = SerializeJsonString(payload) };
                }

                default:
                    RpcErrors.RpcErrors400.MethodInvalid.ThrowRpcError();
                    return null!;
            }
        }
    }

    private static List<string> ReadStringArrayOrThrow(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
        }

        var list = new List<string>();
        foreach (var elem in prop.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.String)
            {
                RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            }

            list.Add(elem.GetString()!);
        }

        return list;
    }

    private static string SerializeStringDictionary(Dictionary<string, string> values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var kv in values)
            {
                writer.WriteString(kv.Key, kv.Value);
            }
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string SerializeStringArray(IReadOnlyList<string> values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var item in values)
            {
                writer.WriteStringValue(item);
            }
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string SerializeJsonString(string value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStringValue(value);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
