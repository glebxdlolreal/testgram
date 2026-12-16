using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.MyPortal.Services;
using StackExchange.Redis;

namespace MyTelegram.MyPortal.Endpoints;

internal static partial class BotFatherEndpoints
{
    public static void MapBotFather(this WebApplication app)
    {
        var domain = app.Configuration["App:BotFatherDomain"];
        if (Uri.CheckHostName(domain) != UriHostNameType.Dns) return;
        var frames = (app.Configuration["App:BotFatherFrameOrigins"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (frames.Any(origin => !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                                 uri.Scheme != "https" || origin != uri.GetLeftPart(UriPartial.Authority)))
            throw new InvalidOperationException("Invalid BotFather frame origin");

        // Only the static shell bootstrap may run inline. Page responses carry data, never executable code.
        var shell = File.ReadAllText(Path.Combine(app.Environment.ContentRootPath, "BotFather", "public", "index.html"))
            .Replace("\r\n", "\n");
        var bootstrap = shell.Split("<script>", StringSplitOptions.None)[1].Split("</script>", StringSplitOptions.None)[0];
        var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(bootstrap)));

        app.MapWhen(context => string.Equals(context.Request.Host.Host, domain, StringComparison.OrdinalIgnoreCase), branch =>
        {
            branch.Use(async (context, next) =>
            {
                var headers = context.Response.Headers;
                headers.CacheControl = "no-store";
                headers.XContentTypeOptions = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";
                headers.ContentSecurityPolicy = "default-src 'none'; base-uri 'none'; form-action 'none'; " +
                    $"connect-src 'self'; img-src 'self' data:; media-src 'self'; font-src 'self'; script-src 'self' 'sha256-{digest}'; style-src 'self' 'unsafe-inline'; frame-ancestors " +
                    (frames.Length == 0 ? "'none'" : string.Join(' ', frames));
                await next();
            });
            branch.UseRouting();
            branch.UseEndpoints(routes =>
            {
                MapWebApp(routes, app.Environment.ContentRootPath);
            });
            branch.Run(context => { context.Response.StatusCode = 404; return Task.CompletedTask; });
        });
    }

    internal static long? Validate(string data, string key, long now)
    {
        if (data.Length is 0 or > 8192 || key.Length < 32) return null;
        var fields = QueryHelpers.ParseQuery(data);
        if (fields.Any(pair => pair.Value.Count != 1 || pair.Key.Contains('\n') || pair.Value.ToString().Contains('\n')) ||
            !fields.Remove("hash", out var signature) || signature.ToString().Length != 64 ||
            !fields.TryGetValue("user", out var user) || !fields.TryGetValue("auth_date", out var date) ||
            !long.TryParse(date.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var issued) ||
            issued < now - 600 || issued > now + 30) return null;

        var check = string.Join('\n', fields.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}"));
        var secret = HMACSHA256.HashData("WebAppData"u8, Encoding.UTF8.GetBytes(key));
        var expected = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(check));
        Span<byte> received = stackalloc byte[32];
        if (Convert.FromHexString(signature.ToString(), received, out _, out _) != System.Buffers.OperationStatus.Done ||
            !CryptographicOperations.FixedTimeEquals(expected, received)) return null;
        try
        {
            using var doc = JsonDocument.Parse(user.ToString());
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("id", out var id) &&
                   id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var owner) && owner > 0 ? owner : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task<IResult> DispatchAsync(HttpContext context, BotFatherCommand command, IMongoDatabase database,
        IConnectionMultiplexer redis, IEventBus bus, IPortalCommandWaiter waiter, CancellationToken cancellationToken,
        Func<JsonElement, IResult> render, IFormFile? upload = null,
        Func<JsonElement, string, IResult>? renderCard = null)
    {
        var header = context.Request.Headers["X-Telegram-Init-Data"];
        if (header.Count != 1 || context.Request.Headers.Origin.Count > 0 &&
            context.Request.Headers.Origin != $"https://{context.Request.Host.Host}") return Results.Unauthorized();
        var app = await database.GetCollection<BsonDocument>("botfather-mini-app").Find(new BsonDocument
            { { "_id", MyTelegramConsts.BotFatherUserId }, { "Url", $"https://{context.Request.Host.Host}/" } })
            .FirstOrDefaultAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (app == null || Validate(header.ToString(), app["SigningKey"].AsString, now) is not long owner)
            return Results.Unauthorized();
        if (command.Action == null || command.Value == null || command.Extra == null || command.Language == null || command.Scope == null)
            return Results.BadRequest();
        var cache = redis.GetDatabase();
        var bucket = $"botfather:requests:{owner}:{now / 60}";
        var count = await cache.StringIncrementAsync(bucket);
        if (count == 1) await cache.KeyExpireAsync(bucket, TimeSpan.FromMinutes(2));
        if (count > 120) return Results.StatusCode(429);
        if (upload != null)
        {
            if (upload.Length is <= 0 or > BotFatherUpload.MaxBytes) return MediaError(upload.Length == 0 ? "File is empty" : "File is too large");
            var budget = $"botfather:upload-bytes:{owner}:{now / 600}";
            var used = await cache.StringIncrementAsync(budget, upload.Length);
            if (used == upload.Length) await cache.KeyExpireAsync(budget, TimeSpan.FromMinutes(11));
            if (used > 8L * BotFatherUpload.MaxBytes) return Results.StatusCode(429);
            using var buffer = new MemoryStream((int)upload.Length);
            await upload.CopyToAsync(buffer, cancellationToken);
            // Keep the file out of RabbitMQ. Only this authenticated owner can claim the staged bytes.
            await cache.StringSetAsync(BotFatherUpload.Input(owner, command.Extra), buffer.ToArray(), TimeSpan.FromMinutes(1));
        }
        var request = new BotFatherWebRequest(Guid.NewGuid(), owner, now + 15, command);
        var mediaOperation = upload != null || command.App is { Picture.Length: > 0 } ||
            command.Profile is { Userpic.Length: > 0 } or { WelcomePicture.Length: > 0 };
        var response = mediaOperation
            ? await waiter.WaitForResultAsync(request.CorrelationId, () => bus.PublishAsync(request), cancellationToken, TimeSpan.FromSeconds(35))
            : await waiter.WaitForResultAsync(request.CorrelationId, () => bus.PublishAsync(request), cancellationToken);
        if (response == null) return Results.StatusCode(504);
        if (response.StartsWith("error:", StringComparison.Ordinal))
        {
            if (upload != null) return MediaError(response[6..]);
            return context.Request.Method == "GET" ? PageError(response[6..]) : WebError(response[6..]);
        }
        if (renderCard != null || command.Action is "token" or "revokeAccessToken")
        {
            var bot = await database.GetCollection<BsonDocument>("botfather-bot-state")
                .Find(new BsonDocument { { "OwnerId", owner }, { "BotUserId", command.BotId } })
                .Project(Builders<BsonDocument>.Projection.Include("Token")).FirstOrDefaultAsync(cancellationToken);
            if (bot?.GetValue("Token", "") is not BsonString { Value: { Length: > 0 } token })
                return renderCard == null ? Results.NotFound() : PageError("TOKEN_UNAVAILABLE");
            return renderCard == null ? Results.Ok(new { ok = true, token }) : renderCard(JsonSerializer.Deserialize<JsonElement>(response), token);
        }
        return render(JsonSerializer.Deserialize<JsonElement>(response));
    }
}
