using MongoDB.Bson;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.WallPapers;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Loads chat-theme settings for a unique star gift.
///
/// The theme is owned by the <b>gift type</b> (the star-gifts document
/// addressed by GiftId), not by each individual NFT. This way every
/// collectible of the same gift — existing, freshly upgraded or recently
/// transferred — inherits the released theme automatically.
///
/// Source priority:
///   1. the unique-gift document itself (legacy per-NFT theme),
///   2. the gift-type document (released theme),
///   3. fallback light + dark pair generated from the gift's backdrop attribute
///      when <c>ThemeAvailable</c> is set without explicit <c>ThemeSettings</c>.
/// </summary>
public static class StarGiftThemeHelper
{
    public static TVector<MyTelegram.Schema.IThemeSettings>? LoadThemeSettings(
        UniqueStarGiftDocument uniqueGift,
        StarGiftDocument? giftType = null)
    {
        var source = uniqueGift.ThemeSettings is { Length: > 0 }
            ? uniqueGift.ThemeSettings
            : giftType?.ThemeSettings is { Length: > 0 }
                ? giftType.ThemeSettings
                : null;

        if (source != null)
        {
            var settings = new TVector<MyTelegram.Schema.IThemeSettings>();
            foreach (var item in source)
            {
                var baseThemeName = item.BaseTheme ?? "classic";
                var themeSettings = new MyTelegram.Schema.TThemeSettings
                {
                    BaseTheme = ThemeFormatHelper.NameToBaseTheme(baseThemeName),
                    AccentColor = item.AccentColor,
                    OutboxAccentColor = item.OutboxAccentColor,
                    MessageColorsAnimated = item.MessageColorsAnimated,
                    MessageColors = item.MessageColors is { Length: > 0 }
                        ? new TVector<int>(item.MessageColors)
                        : null
                };

                if (item.Wallpaper?.Settings is { } wp)
                {
                    themeSettings.Wallpaper = new MyTelegram.Schema.TWallPaperNoFile
                    {
                        Id = item.Wallpaper.Id,
                        Dark = item.Wallpaper.Dark,
                        Settings = WallPaperSettingsHelper.PairSharedFlags(new MyTelegram.Schema.TWallPaperSettings
                        {
                            Blur = wp.Blur,
                            Motion = wp.Motion,
                            BackgroundColor = wp.BackgroundColor,
                            SecondBackgroundColor = wp.SecondBackgroundColor,
                            ThirdBackgroundColor = wp.ThirdBackgroundColor,
                            FourthBackgroundColor = wp.FourthBackgroundColor,
                            Intensity = wp.Intensity,
                            Rotation = wp.Rotation,
                            Emoticon = string.IsNullOrEmpty(wp.Emoticon) ? null : wp.Emoticon
                        })
                    };
                }

                settings.Add(themeSettings);
            }

            if (HasLightAndDark(settings))
            {
                return settings;
            }
        }

        if (uniqueGift.ThemeAvailable || (giftType?.ThemeAvailable ?? false))
        {
            var backdrop = uniqueGift.Attributes.FirstOrDefault(a =>
                string.Equals(a.Type, "backdrop", StringComparison.OrdinalIgnoreCase));
            var center = backdrop?.CenterColor ?? giftType?.BackgroundCenterColor ?? 0x3390EC;
            var edge = backdrop?.EdgeColor ?? giftType?.BackgroundEdgeColor ?? 0x6FB1F6;
            return BuildBackdropFallback(center, edge);
        }

        return null;
    }

    public static TVector<MyTelegram.Schema.IThemeSettings>? LoadThemeSettings(
        BsonDocument uniqueGiftDoc,
        BsonDocument? giftTypeDoc = null)
    {
        var source = ReadThemeArray(uniqueGiftDoc)
                     ?? ReadThemeArray(giftTypeDoc);

        if (source != null)
        {
            var settings = new TVector<MyTelegram.Schema.IThemeSettings>();
            foreach (var settingDoc in source)
            {
                if (!settingDoc.IsBsonDocument)
                {
                    continue;
                }

                var setting = settingDoc.AsBsonDocument;
                var baseThemeName = setting.Contains("BaseTheme") && !setting["BaseTheme"].IsBsonNull
                    ? setting["BaseTheme"].AsString
                    : "classic";

                var themeSettings = new MyTelegram.Schema.TThemeSettings
                {
                    BaseTheme = ThemeFormatHelper.NameToBaseTheme(baseThemeName),
                    AccentColor = setting.Contains("AccentColor") && !setting["AccentColor"].IsBsonNull
                        ? setting["AccentColor"].ToInt32()
                        : 0,
                    MessageColorsAnimated = setting.Contains("MessageColorsAnimated") &&
                                            !setting["MessageColorsAnimated"].IsBsonNull &&
                                            setting["MessageColorsAnimated"].ToBoolean()
                };

                if (setting.Contains("MessageColors") && setting["MessageColors"].IsBsonArray)
                {
                    var colors = new TVector<int>(
                        setting["MessageColors"].AsBsonArray
                            .Where(c => !c.IsBsonNull)
                            .Select(c => c.ToInt32()));
                    if (colors.Count > 0)
                    {
                        themeSettings.MessageColors = colors;
                    }
                }

                if (setting.Contains("OutboxAccentColor") && !setting["OutboxAccentColor"].IsBsonNull)
                {
                    themeSettings.OutboxAccentColor = setting["OutboxAccentColor"].ToInt32();
                }

                if (setting.Contains("Wallpaper") && setting["Wallpaper"].IsBsonDocument)
                {
                    var wp = setting["Wallpaper"].AsBsonDocument;
                    var wpSettings = WallPaperSettingsSerializer.FromBson(
                        wp.GetValue("Settings", BsonNull.Value));

                    themeSettings.Wallpaper = new MyTelegram.Schema.TWallPaperNoFile
                    {
                        Id = wp.Contains("Id") && !wp["Id"].IsBsonNull ? wp["Id"].ToInt64() : 0L,
                        Dark = wp.Contains("Dark") && !wp["Dark"].IsBsonNull && wp["Dark"].ToBoolean(),
                        Settings = wpSettings
                    };
                }

                settings.Add(themeSettings);
            }

            if (HasLightAndDark(settings))
            {
                return settings;
            }
        }

        var themeAvailable = ReadBool(uniqueGiftDoc, "ThemeAvailable") || ReadBool(giftTypeDoc, "ThemeAvailable");
        if (!themeAvailable)
        {
            return null;
        }

        var (centerColor, edgeColor) = ExtractBackdropColors(uniqueGiftDoc, giftTypeDoc);
        return BuildBackdropFallback(centerColor, edgeColor);
    }

    public static bool HasLightAndDark(TVector<MyTelegram.Schema.IThemeSettings>? settings)
    {
        if (settings == null || settings.Count == 0)
        {
            return false;
        }

        var hasLight = false;
        var hasDark = false;
        foreach (var item in settings.OfType<MyTelegram.Schema.TThemeSettings>())
        {
            if (ThemeFormatHelper.IsDarkBaseTheme(item.BaseTheme))
            {
                hasDark = true;
            }
            else
            {
                hasLight = true;
            }
        }

        return hasLight && hasDark;
    }

    private static TVector<MyTelegram.Schema.IThemeSettings> BuildBackdropFallback(int centerColor, int edgeColor)
    {
        var lightCenter = centerColor & 0xFFFFFF;
        var lightEdge = edgeColor & 0xFFFFFF;
        var darkCenter = Darken(lightCenter);
        var darkEdge = Darken(lightEdge);

        return new TVector<MyTelegram.Schema.IThemeSettings>
        {
            new MyTelegram.Schema.TThemeSettings
            {
                BaseTheme = new MyTelegram.Schema.TBaseThemeClassic(),
                AccentColor = lightCenter,
                OutboxAccentColor = lightEdge,
                MessageColorsAnimated = true,
                MessageColors = new TVector<int>(lightCenter, lightEdge),
                Wallpaper = new MyTelegram.Schema.TWallPaperNoFile
                {
                    Id = 0,
                    Dark = false,
                    Settings = new MyTelegram.Schema.TWallPaperSettings
                    {
                        BackgroundColor = 0xFFFFFF,
                        Intensity = 0
                    }
                }
            },
            new MyTelegram.Schema.TThemeSettings
            {
                BaseTheme = new MyTelegram.Schema.TBaseThemeNight(),
                AccentColor = darkCenter,
                MessageColorsAnimated = true,
                MessageColors = new TVector<int>(darkCenter, darkEdge),
                Wallpaper = new MyTelegram.Schema.TWallPaperNoFile
                {
                    Id = 0,
                    Dark = true,
                    Settings = new MyTelegram.Schema.TWallPaperSettings
                    {
                        BackgroundColor = 0x0F0F0F,
                        Intensity = 0
                    }
                }
            }
        };
    }

    private static int Darken(int rgb)
    {
        var r = (int)(((rgb >> 16) & 0xFF) * 0.8);
        var g = (int)(((rgb >> 8) & 0xFF) * 0.8);
        var b = (int)((rgb & 0xFF) * 0.8);
        return (r << 16) | (g << 8) | b;
    }

    private static (int Center, int Edge) ExtractBackdropColors(BsonDocument uniqueGiftDoc, BsonDocument? giftTypeDoc)
    {
        if (uniqueGiftDoc.Contains("Attributes") && uniqueGiftDoc["Attributes"].IsBsonArray)
        {
            foreach (var attr in uniqueGiftDoc["Attributes"].AsBsonArray.OfType<BsonDocument>())
            {
                if (attr.Contains("Type") && string.Equals(attr["Type"].AsString, "backdrop", StringComparison.OrdinalIgnoreCase))
                {
                    var center = attr.Contains("CenterColor") && !attr["CenterColor"].IsBsonNull
                        ? attr["CenterColor"].ToInt32()
                        : 0x3390EC;
                    var edge = attr.Contains("EdgeColor") && !attr["EdgeColor"].IsBsonNull
                        ? attr["EdgeColor"].ToInt32()
                        : 0x6FB1F6;
                    return (center, edge);
                }
            }
        }

        var fallbackCenter = giftTypeDoc != null && giftTypeDoc.Contains("BackgroundCenterColor") && !giftTypeDoc["BackgroundCenterColor"].IsBsonNull
            ? giftTypeDoc["BackgroundCenterColor"].ToInt32()
            : 0x3390EC;
        var fallbackEdge = giftTypeDoc != null && giftTypeDoc.Contains("BackgroundEdgeColor") && !giftTypeDoc["BackgroundEdgeColor"].IsBsonNull
            ? giftTypeDoc["BackgroundEdgeColor"].ToInt32()
            : 0x6FB1F6;
        return (fallbackCenter, fallbackEdge);
    }

    private static BsonArray? ReadThemeArray(BsonDocument? doc)
    {
        if (doc == null) return null;
        return doc.Contains("ThemeSettings") && doc["ThemeSettings"].IsBsonArray && doc["ThemeSettings"].AsBsonArray.Count > 0
            ? doc["ThemeSettings"].AsBsonArray
            : null;
    }

    private static bool ReadBool(BsonDocument? doc, string name) =>
        doc != null && doc.Contains(name) && !doc[name].IsBsonNull && doc[name].ToBoolean();
}
