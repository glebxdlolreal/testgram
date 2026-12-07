using System.Security.Cryptography;
using System.Text;

namespace MyTelegram.Messenger.Services.Themes;

/// <summary>
/// Validation and normalization helpers for Telegram cloud themes and chat themes.
/// <para>See https://corefork.telegram.org/api/themes</para>
/// </summary>
public static class ThemeFormatHelper
{
    public const string MimePrefix = "application/x-tgtheme-";
    public const int MinSlugLength = 5;
    public const int MaxSlugLength = 64;
    public const int MaxTitleLength = 128;
    public const int MaxFormatLength = 32;
    public const int MaxFileNameLength = 255;
    public const int MaxMessageColors = 4;

    private const string SlugAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static bool IsValidFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        var trimmed = format.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxFormatLength)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (!IsFormatChar(ch))
            {
                return false;
            }
        }

        return true;
    }

    public static string NormalizeFormatOrThrow(string? format)
    {
        if (!IsValidFormat(format))
        {
            RpcErrors.RpcErrors400.ThemeFormatInvalid.ThrowRpcError();
        }

        return format!.Trim().ToLowerInvariant();
    }

    public static bool TryExtractFormatFromMime(string? mimeType, out string format)
    {
        format = string.Empty;
        if (string.IsNullOrWhiteSpace(mimeType))
        {
            return false;
        }

        var trimmed = mimeType.Trim();
        if (!trimmed.StartsWith(MimePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var suffix = trimmed[MimePrefix.Length..];
        if (!IsValidFormat(suffix))
        {
            return false;
        }

        format = suffix.ToLowerInvariant();
        return true;
    }

    public static string ExtractFormatFromMimeOrThrow(string? mimeType)
    {
        if (!TryExtractFormatFromMime(mimeType, out var format))
        {
            RpcErrors.RpcErrors400.ThemeMimeInvalid.ThrowRpcError();
        }

        return format;
    }

    /// <summary>
    /// Validates and normalizes an uploaded theme filename.
    /// Accepts extensions used by all official clients (.attheme, .tgios-theme, .palette,
    /// .tdesktop-theme, .tdesktop-palette, .tgx-theme, .unigram-theme, .tgtheme, etc.)
    /// while rejecting path traversal and control characters.
    /// </summary>
    public static string NormalizeFileNameOrThrow(string? fileName, MyTelegram.Schema.IInputFile? file, string format)
    {
        var candidate = !string.IsNullOrWhiteSpace(fileName)
            ? fileName.Trim()
            : ExtractInputFileName(file)?.Trim();

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = $"theme.{DefaultExtension(format)}";
        }

        if (candidate.Length > MaxFileNameLength ||
            candidate.Contains('/') ||
            candidate.Contains('\\') ||
            candidate.Contains("..", StringComparison.Ordinal) ||
            candidate.Any(char.IsControl))
        {
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
        }

        return candidate;
    }

    public static string ValidateTitleOrThrow(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            RpcErrors.RpcErrors400.ThemeTitleInvalid.ThrowRpcError();
        }

        var trimmed = title!.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxTitleLength || trimmed.Any(c => c == '\0'))
        {
            RpcErrors.RpcErrors400.ThemeTitleInvalid.ThrowRpcError();
        }

        return trimmed;
    }

    public static bool IsValidSlug(string? slug)
    {
        if (string.IsNullOrEmpty(slug))
        {
            return false;
        }

        if (slug.Length < MinSlugLength || slug.Length > MaxSlugLength)
        {
            return false;
        }

        foreach (var ch in slug)
        {
            if (!IsSlugChar(ch))
            {
                return false;
            }
        }

        return true;
    }

    public static string ValidateSlugOrThrow(string? slug)
    {
        var trimmed = slug?.Trim();
        if (!IsValidSlug(trimmed))
        {
            RpcErrors.RpcErrors400.ThemeSlugInvalid.ThrowRpcError();
        }

        return trimmed!;
    }

    /// <summary>
    /// Generates a 16-character URL-safe alphanumeric slug (matching tdesktop's kRandomSlugSize = 16).
    /// </summary>
    public static string GenerateRandomSlug(int length = 16)
    {
        return RandomNumberGenerator.GetString(SlugAlphabet, length);
    }

    public static string BaseThemeToName(MyTelegram.Schema.IBaseTheme? baseTheme)
    {
        return baseTheme switch
        {
            MyTelegram.Schema.TBaseThemeClassic => "classic",
            MyTelegram.Schema.TBaseThemeDay => "day",
            MyTelegram.Schema.TBaseThemeNight => "night",
            MyTelegram.Schema.TBaseThemeTinted => "tinted",
            MyTelegram.Schema.TBaseThemeArctic => "arctic",
            _ => "classic"
        };
    }

    public static MyTelegram.Schema.IBaseTheme NameToBaseTheme(string? name)
    {
        return (name ?? string.Empty).ToLowerInvariant() switch
        {
            "classic" => new MyTelegram.Schema.TBaseThemeClassic(),
            "day" => new MyTelegram.Schema.TBaseThemeDay(),
            "night" => new MyTelegram.Schema.TBaseThemeNight(),
            "tinted" => new MyTelegram.Schema.TBaseThemeTinted(),
            "arctic" => new MyTelegram.Schema.TBaseThemeArctic(),
            _ => new MyTelegram.Schema.TBaseThemeClassic()
        };
    }

    public static bool IsDarkBaseTheme(MyTelegram.Schema.IBaseTheme? baseTheme)
    {
        return baseTheme is MyTelegram.Schema.TBaseThemeNight or MyTelegram.Schema.TBaseThemeTinted;
    }

    public static bool IsDarkBaseTheme(string? name)
    {
        return string.Equals(name, "night", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "tinted", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Deterministic 63-bit FNV-1a hash over UTF-8 text.</summary>
    public static long StableTextHash(string value)
    {
        var hash = 0xcbf29ce484222325UL;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            hash = (hash ^ b) * 0x100000001b3UL;
        }

        return (long)(hash & long.MaxValue);
    }

    private static string DefaultExtension(string format) => format switch
    {
        "android" => "attheme",
        "ios" => "tgios-theme",
        "macos" => "palette",
        "tdesktop" => "tdesktop-theme",
        "android_x" => "tgx-theme",
        "unigram" => "unigram-theme",
        _ => "tgtheme"
    };

    private static string? ExtractInputFileName(MyTelegram.Schema.IInputFile? file) => file switch
    {
        MyTelegram.Schema.TInputFile f => f.Name,
        MyTelegram.Schema.TInputFileBig b => b.Name,
        _ => null
    };

    private static bool IsFormatChar(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-';

    private static bool IsSlugChar(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-';
}
