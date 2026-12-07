using MongoDB.Bson;
using MyTelegram.Messenger.Services.WallPapers;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.Themes;

/// <summary>
/// Converts <c>InputThemeSettings</c> / <c>ThemeSettings</c> to and from MongoDB BSON,
/// resolving and building embedded wallpapers through <see cref="IWallPaperCatalog"/>.
/// <para>See https://corefork.telegram.org/constructor/themeSettings</para>
/// </summary>
internal static class ThemeSettingsSerializer
{
    public static async Task<BsonArray> SerializeAsync(
        IRequestInput requestInput,
        IAccessHashHelper2 accessHashHelper,
        IWallPaperCatalog wallPaperCatalog,
        TVector<MyTelegram.Schema.IInputThemeSettings>? inputSettings)
    {
        var array = new BsonArray();
        if (inputSettings == null || inputSettings.Count == 0)
        {
            return array;
        }

        foreach (var item in inputSettings)
        {
            if (item is not MyTelegram.Schema.TInputThemeSettings input)
            {
                RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
                continue;
            }

            if (input.BaseTheme == null)
            {
                RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
            }

            if (input.MessageColors is { Count: > ThemeFormatHelper.MaxMessageColors })
            {
                RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
            }

            var doc = new BsonDocument
            {
                ["BaseTheme"] = ThemeFormatHelper.BaseThemeToName(input.BaseTheme),
                ["AccentColor"] = input.AccentColor,
                ["MessageColorsAnimated"] = input.MessageColorsAnimated
            };

            if (input.OutboxAccentColor.HasValue)
            {
                doc["OutboxAccentColor"] = input.OutboxAccentColor.Value;
            }

            if (input.MessageColors is { Count: > 0 })
            {
                doc["MessageColors"] = new BsonArray(input.MessageColors.Select(c => (BsonValue)c));
            }

            if (input.Wallpaper != null)
            {
                var wpSettings = WallPaperSettingsHelper.PairSharedFlags(
                    input.WallpaperSettings as MyTelegram.Schema.TWallPaperSettings);
                var wpDoc = await SerializeWallPaperAsync(requestInput, accessHashHelper, wallPaperCatalog, input.Wallpaper, wpSettings,
                    ThemeFormatHelper.IsDarkBaseTheme(input.BaseTheme));
                if (wpDoc != null)
                {
                    doc["Wallpaper"] = wpDoc;
                }
            }

            array.Add(doc);
        }

        return array;
    }

    public static async Task<TVector<MyTelegram.Schema.IThemeSettings>?> DeserializeAsync(
        IWallPaperCatalog wallPaperCatalog,
        BsonArray? settingsArray,
        long selfUserId,
        string? fallbackEmoticon = null)
    {
        if (settingsArray == null || settingsArray.Count == 0)
        {
            return null;
        }

        // Batch-load all catalogue wallpapers referenced across all ThemeSettings entries.
        var wallPaperIds = new HashSet<long>();
        foreach (var item in settingsArray)
        {
            if (!item.IsBsonDocument)
            {
                continue;
            }

            var wpId = ExtractWallPaperId(item.AsBsonDocument);
            if (wpId > 0)
            {
                wallPaperIds.Add(wpId);
            }
        }

        var rowsById = new Dictionary<long, WallPaperRow>();
        if (wallPaperIds.Count > 0)
        {
            var rows = await wallPaperCatalog.FindManyAsync(wallPaperIds, []);
            foreach (var row in rows)
            {
                rowsById[row.WallPaperId] = row;
            }
        }

        var result = new TVector<MyTelegram.Schema.IThemeSettings>();
        foreach (var item in settingsArray)
        {
            if (!item.IsBsonDocument)
            {
                continue;
            }

            var doc = item.AsBsonDocument;
            var baseThemeName = GetString(doc, "BaseTheme") ?? "classic";
            var setting = new MyTelegram.Schema.TThemeSettings
            {
                BaseTheme = ThemeFormatHelper.NameToBaseTheme(baseThemeName),
                AccentColor = GetInt32(doc, "AccentColor") ?? 0,
                MessageColorsAnimated = GetBool(doc, "MessageColorsAnimated")
            };

            var outbox = GetInt32(doc, "OutboxAccentColor");
            if (outbox.HasValue)
            {
                setting.OutboxAccentColor = outbox.Value;
            }

            if (doc.Contains("MessageColors") && doc["MessageColors"].IsBsonArray)
            {
                var colors = new TVector<int>();
                foreach (var c in doc["MessageColors"].AsBsonArray)
                {
                    if (!c.IsBsonNull)
                    {
                        colors.Add(c.ToInt32());
                    }
                }

                if (colors.Count > 0)
                {
                    setting.MessageColors = colors;
                }
            }

            setting.Wallpaper = await DeserializeWallPaperAsync(
                wallPaperCatalog,
                doc,
                rowsById,
                selfUserId,
                ThemeFormatHelper.IsDarkBaseTheme(baseThemeName),
                fallbackEmoticon);

            result.Add(setting);
        }

        return result.Count > 0 ? result : null;
    }

    public static void AppendHashInputs(List<long> values, TVector<MyTelegram.Schema.IThemeSettings>? settings)
    {
        if (settings == null || settings.Count == 0)
        {
            return;
        }

        values.Add(settings.Count);
        foreach (var item in settings.OfType<MyTelegram.Schema.TThemeSettings>())
        {
            values.Add(ThemeFormatHelper.StableTextHash(ThemeFormatHelper.BaseThemeToName(item.BaseTheme)));
            values.Add(item.AccentColor);
            values.Add(item.OutboxAccentColor ?? -1);
            values.Add(item.MessageColorsAnimated ? 1 : 0);

            if (item.MessageColors is { Count: > 0 })
            {
                values.Add(item.MessageColors.Count);
                foreach (var color in item.MessageColors)
                {
                    values.Add(color);
                }
            }

            AppendWallPaperHashInputs(values, item.Wallpaper);
        }
    }

    private static void AppendWallPaperHashInputs(List<long> values, MyTelegram.Schema.IWallPaper? wallpaper)
    {
        if (wallpaper == null)
        {
            return;
        }

        switch (wallpaper)
        {
            case MyTelegram.Schema.TWallPaper wp:
                values.Add(1);
                values.Add(wp.Id);
                values.Add(wp.AccessHash);
                values.Add(wp.Dark ? 1 : 0);
                values.Add(wp.Pattern ? 1 : 0);
                AppendWallPaperSettingsHashInputs(values, wp.Settings as MyTelegram.Schema.TWallPaperSettings);
                break;
            case MyTelegram.Schema.TWallPaperNoFile noFile:
                values.Add(2);
                values.Add(noFile.Id);
                values.Add(noFile.Dark ? 1 : 0);
                AppendWallPaperSettingsHashInputs(values, noFile.Settings as MyTelegram.Schema.TWallPaperSettings);
                break;
        }
    }

    private static void AppendWallPaperSettingsHashInputs(List<long> values,
        MyTelegram.Schema.TWallPaperSettings? settings)
    {
        if (settings == null)
        {
            return;
        }

        values.Add(settings.Blur ? 1 : 0);
        values.Add(settings.Motion ? 1 : 0);
        values.Add(settings.BackgroundColor ?? -1);
        values.Add(settings.SecondBackgroundColor ?? -1);
        values.Add(settings.ThirdBackgroundColor ?? -1);
        values.Add(settings.FourthBackgroundColor ?? -1);
        values.Add(settings.Intensity ?? -1);
        values.Add(settings.Rotation ?? -1);
        if (!string.IsNullOrEmpty(settings.Emoticon))
        {
            values.Add(ThemeFormatHelper.StableTextHash(settings.Emoticon));
        }
    }

    private static async Task<BsonDocument?> SerializeWallPaperAsync(
        IRequestInput requestInput,
        IAccessHashHelper2 accessHashHelper,
        IWallPaperCatalog wallPaperCatalog,
        MyTelegram.Schema.IInputWallPaper inputWallPaper,
        MyTelegram.Schema.TWallPaperSettings? settings,
        bool defaultDark)
    {
        switch (inputWallPaper)
        {
            case MyTelegram.Schema.TInputWallPaper byId:
            {
                if (byId.Id == 0)
                {
                    RpcErrors.RpcErrors400.WallpaperInvalid.ThrowRpcError();
                }

                var row = await wallPaperCatalog.FindByIdAsync(byId.Id);
                if (row == null ||
                    (!row.IsFill && !await accessHashHelper.IsAccessHashValidAsync(
                        requestInput, byId.Id, byId.AccessHash, AccessHashType.WallPaper)))
                {
                    RpcErrors.RpcErrors400.WallpaperInvalid.ThrowRpcError();
                }

                return new BsonDocument
                {
                    ["Id"] = row!.WallPaperId,
                    ["Dark"] = row.IsDark,
                    ["Settings"] = WallPaperSettingsSerializer.ToBson(settings)
                };
            }
            case MyTelegram.Schema.TInputWallPaperSlug bySlug:
            {
                if (string.IsNullOrWhiteSpace(bySlug.Slug))
                {
                    RpcErrors.RpcErrors400.WallpaperInvalid.ThrowRpcError();
                }

                var row = await wallPaperCatalog.FindBySlugAsync(bySlug.Slug);
                if (row == null)
                {
                    RpcErrors.RpcErrors400.WallpaperInvalid.ThrowRpcError();
                }

                return new BsonDocument
                {
                    ["Id"] = row!.WallPaperId,
                    ["Dark"] = row.IsDark,
                    ["Settings"] = WallPaperSettingsSerializer.ToBson(settings)
                };
            }
            case MyTelegram.Schema.TInputWallPaperNoFile noFile:
            {
                if (noFile.Id != 0)
                {
                    var row = await wallPaperCatalog.FindByIdAsync(noFile.Id);
                    if (row == null)
                    {
                        RpcErrors.RpcErrors400.WallpaperInvalid.ThrowRpcError();
                    }

                    return new BsonDocument
                    {
                        ["Id"] = row!.WallPaperId,
                        ["Dark"] = row.IsDark,
                        ["Settings"] = WallPaperSettingsSerializer.ToBson(settings)
                    };
                }

                // id == 0 represents a solid/gradient color fill defined purely by WallPaperSettings.
                var serializedSettings = WallPaperSettingsSerializer.ToBson(settings);
                if (serializedSettings.IsBsonNull)
                {
                    return null;
                }

                return new BsonDocument
                {
                    ["Id"] = 0L,
                    ["Dark"] = defaultDark,
                    ["Settings"] = serializedSettings
                };
            }
            default:
                RpcErrors.RpcErrors400.WallpaperInvalid.ThrowRpcError();
                return null;
        }
    }

    private static async Task<MyTelegram.Schema.IWallPaper?> DeserializeWallPaperAsync(
        IWallPaperCatalog wallPaperCatalog,
        BsonDocument settingDoc,
        Dictionary<long, WallPaperRow> rowsById,
        long selfUserId,
        bool defaultDark,
        string? fallbackEmoticon)
    {
        if (!settingDoc.Contains("Wallpaper") || !settingDoc["Wallpaper"].IsBsonDocument)
        {
            return null;
        }

        var wpDoc = settingDoc["Wallpaper"].AsBsonDocument;
        var wpId = wpDoc.Contains("Id") && !wpDoc["Id"].IsBsonNull ? wpDoc["Id"].ToInt64() : 0L;
        var dark = wpDoc.Contains("Dark") && !wpDoc["Dark"].IsBsonNull ? wpDoc["Dark"].ToBoolean() : defaultDark;
        var wpSettings = WallPaperSettingsSerializer.FromBson(wpDoc.GetValue("Settings", BsonNull.Value))
            as MyTelegram.Schema.TWallPaperSettings;

        if (!string.IsNullOrEmpty(fallbackEmoticon))
        {
            wpSettings ??= new MyTelegram.Schema.TWallPaperSettings();
            if (string.IsNullOrEmpty(wpSettings.Emoticon))
            {
                wpSettings.Emoticon = fallbackEmoticon;
            }
        }

        if (wpId > 0 && rowsById.TryGetValue(wpId, out var row))
        {
            var effectiveSettings = MergeSettings(wpSettings, row.Settings as MyTelegram.Schema.TWallPaperSettings,
                fallbackEmoticon);
            var built = await wallPaperCatalog.BuildAsync(row, selfUserId, effectiveSettings);
            if (built != null)
            {
                return built;
            }
        }

        if (wpSettings == null)
        {
            return null;
        }

        return new MyTelegram.Schema.TWallPaperNoFile
        {
            Id = wpId,
            Dark = dark,
            Settings = WallPaperSettingsHelper.PairSharedFlags(wpSettings)
        };
    }

    private static MyTelegram.Schema.IWallPaperSettings? MergeSettings(
        MyTelegram.Schema.TWallPaperSettings? overrideSettings,
        MyTelegram.Schema.TWallPaperSettings? rowSettings,
        string? fallbackEmoticon)
    {
        var chosen = overrideSettings ?? rowSettings;
        if (chosen == null && string.IsNullOrEmpty(fallbackEmoticon))
        {
            return null;
        }

        var copy = new MyTelegram.Schema.TWallPaperSettings
        {
            Blur = chosen?.Blur ?? false,
            Motion = chosen?.Motion ?? false,
            BackgroundColor = chosen?.BackgroundColor,
            SecondBackgroundColor = chosen?.SecondBackgroundColor,
            ThirdBackgroundColor = chosen?.ThirdBackgroundColor,
            FourthBackgroundColor = chosen?.FourthBackgroundColor,
            Intensity = chosen?.Intensity,
            Rotation = chosen?.Rotation,
            Emoticon = !string.IsNullOrEmpty(chosen?.Emoticon) ? chosen.Emoticon : fallbackEmoticon
        };

        return WallPaperSettingsHelper.PairSharedFlags(copy);
    }

    private static long ExtractWallPaperId(BsonDocument settingDoc)
    {
        if (!settingDoc.Contains("Wallpaper") || !settingDoc["Wallpaper"].IsBsonDocument)
        {
            return 0L;
        }

        var wpDoc = settingDoc["Wallpaper"].AsBsonDocument;
        return wpDoc.Contains("Id") && !wpDoc["Id"].IsBsonNull ? wpDoc["Id"].ToInt64() : 0L;
    }

    private static int? GetInt32(BsonDocument doc, string name) =>
        doc.Contains(name) && !doc[name].IsBsonNull ? doc[name].ToInt32() : null;

    private static string? GetString(BsonDocument doc, string name) =>
        doc.Contains(name) && !doc[name].IsBsonNull ? doc[name].AsString : null;

    private static bool GetBool(BsonDocument doc, string name) =>
        doc.Contains(name) && !doc[name].IsBsonNull && doc[name].ToBoolean();
}
