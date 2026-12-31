using System.Text.Json;
using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Services.Wallets;

internal static class WalletNftMapper
{
    public static TNftItem? ToItem(JsonElement nft)
    {
        if (nft.ValueKind != JsonValueKind.Object ||
            !TryText(nft, "address", out var address) ||
            !TryText(nft, "owner_address", out var ownerAddress) ||
            !nft.TryGetProperty("index", out var indexValue))
        {
            return null;
        }

        var item = new TNftItem
        {
            Address = address,
            OwnerAddress = ownerAddress,
            Index = indexValue.ValueKind == JsonValueKind.String ? indexValue.GetString()! : indexValue.ToString(),
            CollectionAddress = Text(nft, "collection_address")
        };

        if (nft.TryGetProperty("content", out var content))
            MapContent(item, content);

        return item;
    }

    private static void MapContent(TNftItem item, JsonElement content)
    {
        item.Extra = new TDataJSON { Data = content.GetRawText() };
        if (content.ValueKind == JsonValueKind.Object)
        {
            item.Name = Text(content, "name");
            item.Description = Text(content, "description");
            item.Image = ToDocument(content, ["image", "image_url"], ["image_mime_type", "mime_type"], "image/webp");
            item.ImageSmall = ToDocument(content, ["image_small", "image_small_url", "preview_url"],
                ["image_small_mime_type", "preview_mime_type"], "image/jpeg");
            item.ContentUrl = ToDocument(content, ["content_url", "uri"], ["content_mime_type"], "application/json");
            item.Lottie = ToDocument(content, ["lottie_tgs", "lottie", "lottie_url"], ["lottie_mime_type"], "application/x-tgsticker");
            if (content.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array)
            {
                item.Attributes = new TVector<INftAttribute>(attrs.EnumerateArray()
                    .Where(attribute => attribute.ValueKind == JsonValueKind.Object &&
                        TryText(attribute, "trait_type", out _) && attribute.TryGetProperty("value", out _))
                    .Select(attribute => (INftAttribute)new TNftAttribute
                    {
                        TraitType = Text(attribute, "trait_type")!,
                        Value = attribute.GetProperty("value").ToString()
                    }));
            }
        }
    }

    internal static async Task<bool> MapGiftAsync(TNftItem item, JsonElement content, string path, int size,
        WalletService.GiftMedia media, CancellationToken ct)
    {
        // Fragment metadata intentionally contains no chain address or proxy-only URLs. The address
        // and URI are verified by WalletChain against Mongo and the signed TON item before this method.
        if (Text(content, "gift_address") is { } declaredAddress && declaredAddress != item.Address ||
            Text(content, "content_url") is { } declaredContent && declaredContent != path + ".json" ||
            Text(content, "image") != path + ".webp" ||
            Text(content, "lottie") != path + ".lottie.json")
            return false;

        MapContent(item, content);
        async Task<IWebDocument> Register(string suffix, string mime, int length)
        {
            var url = path + suffix;
            if (!await media.Registrar.EnsureRegisteredAsync(media.Owner, url, mime, length, [], ct))
                return new TWebDocumentNoProxy { Url = url, Size = length, MimeType = mime, Attributes = [] };
            return new TWebDocument { Url = url, AccessHash = media.Signer.Sign(url), Size = length,
                MimeType = mime, Attributes = [] };
        }
        item.ContentUrl = await Register(".json", "application/json", size);
        item.Image = item.ImageSmall = await Register(".webp", "image/webp", item.Image?.Size ?? 0);
        item.Lottie = await Register(".tgs", "application/x-tgsticker", item.Lottie?.Size ?? 0);
        return true;
    }

    private static IWebDocument? ToDocument(JsonElement content, string[] urlKeys, string[] mimeKeys,
        string defaultMimeType)
    {
        JsonElement media = default;
        string? mediaKey = null;
        foreach (var key in urlKeys)
        {
            if (!content.TryGetProperty(key, out media) || media.ValueKind is not (JsonValueKind.String or JsonValueKind.Object))
                continue;
            mediaKey = key;
            break;
        }

        var url = media.ValueKind == JsonValueKind.Object
            ? Text(media, "url") ?? Text(media, "uri")
            : media.ValueKind == JsonValueKind.String ? media.GetString() : null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var size = Int32(media, "size") ?? Int32(content, (mediaKey ?? urlKeys[0]) + "_size") ?? 0;
        var mimeType = Text(media, "mime_type") ?? mimeKeys.Select(key => Text(content, key))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? MimeFromUrl(uri, defaultMimeType);
        return new TWebDocumentNoProxy
        {
            Url = uri.AbsoluteUri,
            Size = size,
            MimeType = mimeType,
            Attributes = []
        };
    }

    private static string MimeFromUrl(Uri uri, string fallback) => Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".json" => "application/json",
        ".tgs" => "application/x-tgsticker",
        _ => fallback
    };

    private static string? Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static int? Int32(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) &&
        item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) && number > 0 ? number : null;

    private static bool TryText(JsonElement value, string key, out string text)
    {
        text = Text(value, key)!;
        return !string.IsNullOrWhiteSpace(text);
    }
}
