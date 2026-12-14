namespace MyTelegram.Messenger.Extensions;

public static class AppConfigExtensions
{
    public static void EnsurePaidMessageAllowed(this IAppConfigHelper config, long? price)
    {
        if (price is > 0 && (!config.GetBoolValue("stars_paid_messages_available", false) ||
                            price > config.GetInt64Value("stars_paid_message_amount_max", 0)))
            RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
    }

    /// <summary>
    /// Reads a numeric app config value (see <c>help.getAppConfig</c>) so handlers enforce the very
    /// same limits they advertise to clients instead of hardcoding them.
    /// </summary>
    public static int GetInt32Value(this IAppConfigHelper appConfigHelper, string key, int defaultValue)
    {
        if (appConfigHelper.GetAppConfig() is not TJsonObject jsonObject)
        {
            return defaultValue;
        }

        var item = jsonObject.Value.FirstOrDefault(p => p is TJsonObjectValue { } value && value.Key == key);
        if (item is TJsonObjectValue { Value: TJsonNumber number })
        {
            return (int)number.Value;
        }

        return defaultValue;
    }

    /// <summary>
    /// Reads an app config value that holds an array of strings, such as <c>pending_suggestions</c>.
    /// </summary>
    public static List<string> GetStringListValue(this IAppConfigHelper appConfigHelper, string key)
    {
        if (appConfigHelper.GetAppConfig() is not TJsonObject jsonObject)
        {
            return [];
        }

        var item = jsonObject.Value.FirstOrDefault(p => p is TJsonObjectValue value && value.Key == key);
        if (item is not TJsonObjectValue { Value: TJsonArray array })
        {
            return [];
        }

        return [.. array.Value.OfType<TJsonString>().Select(p => p.Value).Where(p => !string.IsNullOrEmpty(p))];
    }

    /// <summary>
    /// Reads a 64-bit numeric app config value with a fallback default.
    /// </summary>
    public static long GetInt64Value(this IAppConfigHelper appConfigHelper, string key, long defaultValue)
    {
        return appConfigHelper.GetInt64Value(key) ?? defaultValue;
    }

    /// <summary>
    /// Reads a boolean app config value with a fallback default.
    /// </summary>
    public static bool GetBoolValue(this IAppConfigHelper appConfigHelper, string key, bool defaultValue)
    {
        if (appConfigHelper.GetAppConfig() is not TJsonObject jsonObject)
        {
            return defaultValue;
        }

        var item = jsonObject.Value.FirstOrDefault(p => p is TJsonObjectValue value && value.Key == key);
        if (item is TJsonObjectValue { Value: TJsonBool flag })
        {
            return flag.Value;
        }

        return defaultValue;
    }

    /// <summary>
    /// Reads a string app config value with a fallback default.
    /// </summary>
    public static string GetStringValue(this IAppConfigHelper appConfigHelper, string key, string defaultValue)
    {
        if (appConfigHelper.GetAppConfig() is not TJsonObject jsonObject)
        {
            return defaultValue;
        }

        var item = jsonObject.Value.FirstOrDefault(p => p is TJsonObjectValue value && value.Key == key);
        if (item is TJsonObjectValue { Value: TJsonString str })
        {
            return str.Value;
        }

        return defaultValue;
    }

    /// <summary>
    /// Reads a floating-point app config value with a fallback default.
    /// </summary>
    public static double GetDoubleValue(this IAppConfigHelper appConfigHelper, string key, double defaultValue)
    {
        if (appConfigHelper.GetAppConfig() is not TJsonObject jsonObject)
        {
            return defaultValue;
        }

        var item = jsonObject.Value.FirstOrDefault(p => p is TJsonObjectValue value && value.Key == key);
        if (item is TJsonObjectValue { Value: TJsonNumber number } && double.IsFinite(number.Value))
        {
            return number.Value;
        }

        return defaultValue;
    }

    /// <summary>
    /// Reads an app config value that holds a 64-bit ID. Such IDs are advertised as strings, since
    /// JSON numbers cannot carry them losslessly.
    /// </summary>
    public static long? GetInt64Value(this IAppConfigHelper appConfigHelper, string key)
    {
        if (appConfigHelper.GetAppConfig() is not TJsonObject jsonObject)
        {
            return null;
        }

        var item = jsonObject.Value.FirstOrDefault(p => p is TJsonObjectValue value && value.Key == key);

        return item switch
        {
            TJsonObjectValue { Value: TJsonString { Value: { Length: > 0 } text } }
                when long.TryParse(text, out var parsed) => parsed,
            TJsonObjectValue { Value: TJsonNumber number } => (long)number.Value,
            _ => null
        };
    }
}
