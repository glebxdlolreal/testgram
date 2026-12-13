using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Services.Ai;

/// <summary>
/// External AI text editing (<c>messages.composeMessageWithAI</c>) and summarization
/// (<c>messages.summarizeText</c>) client backed by the configured AI HTTP API.
/// </summary>
public interface IAiTextService
{
    /// <summary>True when AI is enabled and configured with a non-empty base URL and API key.</summary>
    bool IsEnabled { get; }

    Task<IReadOnlyList<TAiComposeToneDefault>> GetDefaultTonesAsync(CancellationToken cancellationToken = default);
    Task<IAiComposeToneExample> GetDefaultExampleAsync(string tone, int index, CancellationToken cancellationToken = default);

    Task<Schema.Messages.IComposedMessageWithAI> ComposeAsync(ITextWithEntities text, AiEdit edit,
        CancellationToken cancellationToken = default);
    Task<TRichMessage> ComposeRichAsync(string content, string format, bool rtl, bool noAutolink, AiEdit edit,
        CancellationToken cancellationToken = default);

    Task<MyTelegram.Schema.ITextWithEntities> SummarizeAsync(
        string text,
        string? toLang,
        string? tone,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class AiTextService : IAiTextService, ISingletonDependency
{
    public static readonly RpcError FeatureDisabledError = new(400, "FEATURE_DISABLED");
    public static readonly RpcError AiQuotaExceededError = new(400, "AI_QUOTA_EXCEEDED");
    public static readonly RpcError AiTimeoutError = new(500, "AI_TIMEOUT");
    public static readonly RpcError AiRequestFailedError = new(500, "AI_REQUEST_FAILED");

    private static readonly HttpClient SharedHttpClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly IOptionsMonitor<AiOptions> _options;
    private readonly ILogger<AiTextService> _logger;
    private readonly HttpClient _httpClient;

    public AiTextService(
        IOptionsMonitor<AiOptions> options,
        ILogger<AiTextService> logger)
    {
        _options = options;
        _logger = logger;
        _httpClient = SharedHttpClient;
    }

    internal AiTextService(
        IOptionsMonitor<AiOptions> options,
        ILogger<AiTextService> logger,
        HttpMessageHandler httpMessageHandler)
    {
        _options = options;
        _logger = logger;
        _httpClient = new HttpClient(httpMessageHandler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public bool IsEnabled
    {
        get
        {
            var config = _options.CurrentValue;
            return config.Enabled
                   && !string.IsNullOrWhiteSpace(config.ApiKey)
                   && !string.IsNullOrWhiteSpace(config.BaseUrl);
        }
    }

    public async Task<IReadOnlyList<TAiComposeToneDefault>> GetDefaultTonesAsync(CancellationToken cancellationToken = default)
    {
        var body = await GetJsonAsync("/api/styles", cancellationToken);
        return ReadRich(body, root => AiToneCatalog.Read(root.GetProperty("styles")));
    }

    public async Task<IAiComposeToneExample> GetDefaultExampleAsync(string tone, int index, CancellationToken cancellationToken = default)
    {
        var body = await GetJsonAsync($"/api/tones/{Uri.EscapeDataString(tone)}/example?num={index}", cancellationToken);
        return ReadRich(body, root =>
        {
            var example = root.GetProperty("example");
            return new TAiComposeToneExample { From = ReadText(example.GetProperty("from")), To = ReadText(example.GetProperty("to")) };
        });
    }

    private static TTextWithEntities ReadText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return new TTextWithEntities { Text = value.GetString()!, Entities = [] };
        var text = value.GetProperty("text").GetString() ?? throw new JsonException("Missing example text");
        return new TTextWithEntities { Text = text, Entities = value.TryGetProperty("entities", out var entities) ? ParseEntities(entities, text) : [] };
    }

    private Task<string> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        if (!IsEnabled) FeatureDisabledError.ThrowRpcError();
        return SendJsonAsync(_options.CurrentValue, path, null, cancellationToken);
    }

    public async Task<Schema.Messages.IComposedMessageWithAI> ComposeAsync(ITextWithEntities text, AiEdit edit,
        CancellationToken cancellationToken = default)
    {
        var config = EnsureEnabledAndValidateText(text.Text);
        if (text.Entities.Count != 0)
        {
            var formatter = new AiFormattedText();
            var rich = await ComposeRichAsync(formatter.Encode(text), "html", false, false, edit, cancellationToken);
            return formatter.Decode(rich, edit.ProofreadOnly);
        }
        var json = edit.TranslateToLang is { } language
            ? await PostJsonAsync(config, "/api/translate/ai", new { text = text.Text, to_lang = language,
                edit.Tone, edit.Emojify, edit.Proofread, edit.SingleUsePrompt }, cancellationToken)
            : await PostJsonAsync(config, "/api/compose", new { text = text.Text, edit.Proofread,
                edit.Emojify, edit.TranslateToLang, edit.Tone, edit.SingleUsePrompt }, cancellationToken);
        var result = ParseComposeResponse(json);
        if (!edit.ProofreadOnly) result.DiffText = null;
        return result;
    }

    public async Task<TRichMessage> ComposeRichAsync(string content, string format, bool rtl, bool noAutolink,
        AiEdit edit, CancellationToken cancellationToken = default)
    {
        var config = EnsureEnabledAndValidateText(content, rich: true);
        var body = edit.TranslateToLang is { } language
            ? await PostJsonAsync(config, "/api/translate/ai/rich", new { content, format, to_lang = language,
                rtl, noautolink = noAutolink, edit.Tone, edit.Emojify, edit.Proofread, edit.SingleUsePrompt }, cancellationToken)
            : await PostJsonAsync(config, "/api/compose/rich", new { content, format, rtl, noautolink = noAutolink,
                edit.Proofread, edit.Emojify, edit.TranslateToLang, edit.Tone, edit.SingleUsePrompt }, cancellationToken);
        return ReadRich(body, root => AiRichResponse.Read(root.GetProperty("rich_message")));
    }

    private T ReadRich<T>(string body, Func<JsonElement,T> read)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            EnsureStatusOk(doc.RootElement, "rich");
            return read(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or NullReferenceException or FormatException)
        {
            _logger.LogWarning("Malformed rich response from AI provider ({Type})", ex.GetType().Name);
            throw new RpcException(AiRequestFailedError);
        }
    }

    public async Task<MyTelegram.Schema.ITextWithEntities> SummarizeAsync(
        string text,
        string? toLang,
        string? tone,
        CancellationToken cancellationToken = default)
    {
        var config = EnsureEnabledAndValidateText(text, summary: true);

        var payload = new SummarizeApiRequest(
            Text: text,
            ToLang: string.IsNullOrWhiteSpace(toLang) ? SummaryLanguage.Detect(text) ?? "und" : toLang.Trim(),
            Tone: string.IsNullOrWhiteSpace(tone) ? null : tone.Trim());

        var responseBody = await PostJsonAsync(config, "/api/summarize", payload, cancellationToken);
        return ParseSummarizeResponse(responseBody);
    }

    private AiOptions EnsureEnabledAndValidateText(string text, bool summary = false, bool rich = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();
        }

        var config = _options.CurrentValue;
        var maxLength = summary ? Math.Clamp(config.MaxSummaryLength, 1, 24000)
            : rich ? 131072 : config.MaxInputLength > 0 ? config.MaxInputLength : 4096;
        if (text.Length > maxLength)
        {
            RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
        }

        if (!config.Enabled || string.IsNullOrWhiteSpace(config.ApiKey) || string.IsNullOrWhiteSpace(config.BaseUrl))
        {
            FeatureDisabledError.ThrowRpcError();
        }

        return config;
    }

    private Task<string> PostJsonAsync<T>(AiOptions config, string endpointPath, T payload, CancellationToken cancellationToken) =>
        SendJsonAsync(config, endpointPath, System.Text.Json.JsonSerializer.Serialize(payload, RequestJsonOptions), cancellationToken);

    private async Task<string> SendJsonAsync(AiOptions config, string endpointPath, string? json, CancellationToken cancellationToken)
    {
        var timeoutSeconds = Math.Clamp(config.TimeoutSeconds, 1, 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var url = $"{config.BaseUrl.TrimEnd('/')}{endpointPath}";

        using var request = new HttpRequestMessage(json == null ? HttpMethod.Get : HttpMethod.Post, url)
        {
            Content = json == null ? null : new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                HandleHttpFailure(response, endpointPath, body);
            }

            return body;
        }
        catch (RpcException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("AI request to {Endpoint} timed out after {TimeoutSeconds}s", endpointPath, timeoutSeconds);
            TimeoutError(endpointPath).ThrowRpcError();
            return string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "AI request to {Endpoint} failed", endpointPath);
            AiRequestFailedError.ThrowRpcError();
            return string.Empty;
        }
    }

    private static RpcError TimeoutError(string path) => (path.StartsWith("/api/compose", StringComparison.Ordinal) || path.StartsWith("/api/translate/ai", StringComparison.Ordinal))
        ? new RpcError(500, "AICOMPOSE_TIMEOUT") : AiTimeoutError;

    private void HandleHttpFailure(HttpResponseMessage response, string endpointPath, string body)
    {
        var status = response.StatusCode;
        _logger.LogWarning("AI provider returned {Status} for {Endpoint}", (int)status, endpointPath);
        try
        {
            using var json = JsonDocument.Parse(body);
            ThrowTelegramError(json.RootElement);
        }
        catch (JsonException) { }
        if (status == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            var seconds = retry?.Delta?.TotalSeconds ?? (retry?.Date - DateTimeOffset.UtcNow)?.TotalSeconds;
            if (!seconds.HasValue)
            {
                try
                {
                    using var json = JsonDocument.Parse(body);
                    if (json.RootElement.ValueKind == JsonValueKind.Object && TryGetInt32(json.RootElement, "retry_after", out var n))
                        seconds = n;
                }
                catch (JsonException) { }
            }
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError((int)Math.Clamp(Math.Ceiling(seconds ?? 1), 1, int.MaxValue));
        }
        if (status is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
            TimeoutError(endpointPath).ThrowRpcError();
        AiRequestFailedError.ThrowRpcError();
    }

    // The provider forwards Pyrogram's human-readable exception in `error`. MTProto clients match
    // the original numeric code and identifier (the bracketed prefix), including unknown future RPCs.
    private static void ThrowTelegramError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !TryGetString(root, "error", out var error)) return;
        var match = System.Text.RegularExpressions.Regex.Match(error,
            @"^(?:Telegram says:\s*)?\[(?<code>[1-5][0-9]{2}) (?<name>[A-Z][A-Z0-9_]{0,127})\](?:\s|$)");
        if (!match.Success) return;
        var name = match.Groups["name"].Value;
        if (name == "FLOOD_WAIT_X")
        {
            if (!TryGetInt32(root, "retry_after", out var seconds))
            {
                var delay = System.Text.RegularExpressions.Regex.Match(error, @"(?i)wait of (\d{1,10}) seconds?");
                if (!delay.Success || !int.TryParse(delay.Groups[1].Value, out seconds)) seconds = 1;
            }
            name = $"FLOOD_WAIT_{Math.Max(1, seconds)}";
        }
        new RpcError(int.Parse(match.Groups["code"].Value), name).ThrowRpcError();
    }

    internal MyTelegram.Schema.Messages.TComposedMessageWithAI ParseComposeResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            EnsureStatusOk(root, "/api/compose");

            if (!root.TryGetProperty("result", out var resultElement) || resultElement.ValueKind != JsonValueKind.String)
            {
                _logger.LogError("AI compose response is missing a string 'result' field");
                AiRequestFailedError.ThrowRpcError();
            }

            var resultText = resultElement.GetString() ?? string.Empty;
            var resultEntities = root.TryGetProperty("entities", out var entitiesElement)
                ? ParseEntities(entitiesElement, resultText)
                : new TVector<IMessageEntity>();

            TTextWithEntities? diffTextWithEntities = null;
            if (root.TryGetProperty("diff_text", out var diffTextElement) &&
                diffTextElement.ValueKind == JsonValueKind.String)
            {
                var diffText = diffTextElement.GetString() ?? string.Empty;
                var diffEntities = root.TryGetProperty("diff_entities", out var diffEntitiesElement)
                    ? ParseEntities(diffEntitiesElement, diffText)
                    : new TVector<IMessageEntity>();

                diffTextWithEntities = new TTextWithEntities
                {
                    Text = diffText,
                    Entities = diffEntities
                };
            }

            return new MyTelegram.Schema.Messages.TComposedMessageWithAI
            {
                ResultText = new TTextWithEntities
                {
                    Text = resultText,
                    Entities = resultEntities
                },
                DiffText = diffTextWithEntities
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse AI compose JSON response");
            AiRequestFailedError.ThrowRpcError();
            return null!;
        }
    }

    internal TTextWithEntities ParseSummarizeResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            EnsureStatusOk(root, "/api/summarize");

            if (!root.TryGetProperty("summary", out var summaryElement) || summaryElement.ValueKind != JsonValueKind.String)
            {
                _logger.LogError("AI summarize response is missing a string 'summary' field");
                AiRequestFailedError.ThrowRpcError();
            }

            var summaryText = summaryElement.GetString() ?? string.Empty;
            var entities = root.TryGetProperty("entities", out var entitiesElement)
                ? ParseEntities(entitiesElement, summaryText)
                : new TVector<IMessageEntity>();

            return new TTextWithEntities
            {
                Text = summaryText,
                Entities = entities
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse AI summarize JSON response");
            AiRequestFailedError.ThrowRpcError();
            return null!;
        }
    }

    private void EnsureStatusOk(JsonElement root, string endpointPath)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            _logger.LogError("AI response from {Endpoint} was not a JSON object", endpointPath);
            AiRequestFailedError.ThrowRpcError();
        }

        ThrowTelegramError(root);
        if (root.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String)
        {
            var status = statusElement.GetString();
            if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                var errorMessage = root.TryGetProperty("error", out var errElem) && errElem.ValueKind == JsonValueKind.String
                    ? errElem.GetString()
                    : status;
                _logger.LogError("AI service returned non-ok status for {Endpoint}: {Error}", endpointPath, errorMessage);
                AiRequestFailedError.ThrowRpcError();
            }
        }
    }

    internal static TVector<IMessageEntity> ParseEntities(JsonElement element, string text)
    {
        var result = new TVector<IMessageEntity>();
        if (element.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!TryGetString(item, "type", out var rawType) ||
                !TryGetInt32(item, "offset", out var offset) ||
                !TryGetInt32(item, "length", out var length))
            {
                continue;
            }

            if (!IsValidEntityBounds(text, offset, length))
            {
                continue;
            }

            var entity = CreateEntity(NormalizeEntityType(rawType), item, offset, length);
            if (entity != null)
            {
                result.Add(entity);
            }
        }

        return result;
    }

    private static IMessageEntity? CreateEntity(string normalizedType, JsonElement item, int offset, int length)
    {
        switch (normalizedType)
        {
            case "bold":
                return new TMessageEntityBold { Offset = offset, Length = length };
            case "italic":
                return new TMessageEntityItalic { Offset = offset, Length = length };
            case "underline":
                return new TMessageEntityUnderline { Offset = offset, Length = length };
            case "strike" or "strikethrough":
                return new TMessageEntityStrike { Offset = offset, Length = length };
            case "code":
                return new TMessageEntityCode { Offset = offset, Length = length };
            case "pre":
                TryGetString(item, "language", out var language);
                return new TMessageEntityPre
                {
                    Offset = offset,
                    Length = length,
                    Language = language ?? string.Empty
                };
            case "text_url" or "text_link":
                if (!TryGetString(item, "url", out var url) || string.IsNullOrWhiteSpace(url))
                {
                    return null;
                }

                return new TMessageEntityTextUrl
                {
                    Offset = offset,
                    Length = length,
                    Url = url
                };
            case "spoiler":
                return new TMessageEntitySpoiler { Offset = offset, Length = length };
            case "blockquote":
                var collapsed = TryGetBool(item, "collapsed", out var c) && c;
                return new TMessageEntityBlockquote
                {
                    Offset = offset,
                    Length = length,
                    Collapsed = collapsed
                };
            case "expandable_blockquote":
                return new TMessageEntityBlockquote
                {
                    Offset = offset,
                    Length = length,
                    Collapsed = true
                };
            case "custom_emoji":
                if (!TryGetInt64(item, "document_id", out var documentId) &&
                    !TryGetInt64(item, "custom_emoji_id", out documentId))
                {
                    return null;
                }

                return new TMessageEntityCustomEmoji
                {
                    Offset = offset,
                    Length = length,
                    DocumentId = documentId
                };
            case "mention":
                return new TMessageEntityMention { Offset = offset, Length = length };
            case "hashtag":
                return new TMessageEntityHashtag { Offset = offset, Length = length };
            case "cashtag":
                return new TMessageEntityCashtag { Offset = offset, Length = length };
            case "bot_command":
                return new TMessageEntityBotCommand { Offset = offset, Length = length };
            case "url":
                return new TMessageEntityUrl { Offset = offset, Length = length };
            case "email":
                return new TMessageEntityEmail { Offset = offset, Length = length };
            case "phone" or "phone_number":
                return new TMessageEntityPhone { Offset = offset, Length = length };
            case "bank_card":
                return new TMessageEntityBankCard { Offset = offset, Length = length };
            case "text_mention" or "mention_name":
                if (!TryGetInt64(item, "user_id", out var userId))
                {
                    if (!item.TryGetProperty("user", out var userElem) ||
                        userElem.ValueKind != JsonValueKind.Object ||
                        !TryGetInt64(userElem, "id", out userId))
                    {
                        return null;
                    }
                }

                if (userId <= 0)
                {
                    return null;
                }

                return new TMessageEntityMentionName
                {
                    Offset = offset,
                    Length = length,
                    UserId = userId
                };
            case "formatted_date" or "date_time":
                if (!TryGetInt32(item, "date", out var date))
                {
                    return null;
                }

                return new TMessageEntityFormattedDate
                {
                    Offset = offset,
                    Length = length,
                    Date = date,
                    Relative = TryGetBool(item, "relative", out var rel) && rel,
                    ShortTime = TryGetBool(item, "short_time", out var st) && st,
                    LongTime = TryGetBool(item, "long_time", out var lt) && lt,
                    ShortDate = TryGetBool(item, "short_date", out var sd) && sd,
                    LongDate = TryGetBool(item, "long_date", out var ld) && ld,
                    DayOfWeek = TryGetBool(item, "day_of_week", out var dow) && dow
                };
            case "diff_replace":
                TryGetString(item, "old_text", out var oldText);
                return new TMessageEntityDiffReplace
                {
                    Offset = offset,
                    Length = length,
                    OldText = oldText ?? string.Empty
                };
            case "diff_insert":
                return new TMessageEntityDiffInsert { Offset = offset, Length = length };
            case "diff_delete":
                return new TMessageEntityDiffDelete { Offset = offset, Length = length };
            default:
                return null;
        }
    }

    private static string NormalizeEntityType(string rawType)
    {
        var trimmed = rawType.Trim();
        if (trimmed.StartsWith("messageEntity", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["messageEntity".Length..];
        }
        else if (trimmed.StartsWith("message_entity_", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["message_entity_".Length..];
        }

        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        // Convert camelCase / PascalCase to snake_case for uniform matching
        var sb = new StringBuilder(trimmed.Length + 4);
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && trimmed[i - 1] != '_' && !char.IsUpper(trimmed[i - 1]))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else if (c == '-')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool IsValidEntityBounds(string text, int offset, int length)
    {
        if (offset < 0 || length <= 0 || offset > text.Length - length)
        {
            return false;
        }

        if (IsInsideSurrogatePair(text, offset) || IsInsideSurrogatePair(text, offset + length))
        {
            return false;
        }

        return true;
    }

    private static bool IsInsideSurrogatePair(string text, int index) =>
        index > 0 && index < text.Length &&
        char.IsHighSurrogate(text[index - 1]) &&
        char.IsLowSurrogate(text[index]);

    private static bool TryGetString(JsonElement obj, string propertyName, out string value)
    {
        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetInt32(JsonElement obj, string propertyName, out int value)
    {
        if (obj.TryGetProperty(propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value))
            {
                return true;
            }

            if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetInt64(JsonElement obj, string propertyName, out long value)
    {
        if (obj.TryGetProperty(propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
            {
                return true;
            }

            if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetBool(JsonElement obj, string propertyName, out bool value)
    {
        if (obj.TryGetProperty(propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.True)
            {
                value = true;
                return true;
            }

            if (prop.ValueKind == JsonValueKind.False)
            {
                value = false;
                return true;
            }
        }

        value = false;
        return false;
    }

    private sealed record SummarizeApiRequest(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("to_lang")] string? ToLang,
        [property: JsonPropertyName("tone")] string? Tone);
}
