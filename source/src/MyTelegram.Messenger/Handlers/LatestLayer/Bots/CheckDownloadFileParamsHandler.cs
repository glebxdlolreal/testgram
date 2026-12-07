using System.Text;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;
/// <summary>
/// Check if a <a href="https://corefork.telegram.org/api/bots/webapps">mini app</a> can request the download of a specific file: called when handling <a href="https://corefork.telegram.org/api/web-events#web-app-request-file-download">web_app_request_file_download events »</a>
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.checkDownloadFileParams"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CheckDownloadFileParamsHandler(
    IBotWriteAccessService botWriteAccessService) : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestCheckDownloadFileParams, IBool>
{
    public const int MaxFileNameBytes = 255;
    public const int MaxUrlLength = 32768;

    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestCheckDownloadFileParams obj)
    {
        await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        return IsValidDownloadParams(obj.FileName, obj.Url)
            ? new TBoolTrue()
            : new TBoolFalse();
    }

    /// <summary>
    /// Validates Mini App file download parameters per TDLib <c>WebAppManager::check_download_file_params</c>
    /// and Telegram Mini App security rules: HTTPS URL (up to 32768 chars, valid host, no control chars)
    /// and safe filename (1..255 UTF-8 bytes, no path separators, traversal segments, or control chars).
    /// </summary>
    public static bool IsValidDownloadParams(string? fileName, string? url)
    {
        if (!IsValidFileName(fileName) || !IsValidDownloadUrl(url))
        {
            return false;
        }

        return true;
    }

    private static bool IsValidFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (Encoding.UTF8.GetByteCount(fileName) > MaxFileNameBytes)
        {
            return false;
        }

        var trimmed = fileName.Trim();
        if (trimmed is "." or "..")
        {
            return false;
        }

        foreach (var ch in fileName)
        {
            if (ch is '/' or '\\' or '\0' || ch < 0x20 || ch == 0x7f)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlLength)
        {
            return false;
        }

        foreach (var ch in url)
        {
            if (ch < 0x20 || ch == 0x7f)
            {
                return false;
            }
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        return true;
    }
}
