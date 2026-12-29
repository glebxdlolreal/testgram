using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// "Log in with Telegram" buttons (<c>keyboardButtonUrlAuth</c>) and OAuth deep-link authorization
/// (<c>https://t.me/oauth?startapp=...</c>, <c>tg://oauth?token=...</c>,
/// <c>tg://resolve?domain=oauth&amp;startapp=...</c>).
/// See https://corefork.telegram.org/api/url-authorization and https://corefork.telegram.org/api/web-events#oauth-request
/// </summary>
public interface IUrlAuthService
{
    /// <summary>Turns the inputKeyboardButtonUrlAuth buttons a bot sends into the keyboardButtonUrlAuth clients get.</summary>
    Task<IReplyMarkup?> NormalizeAsync(long senderUserId, IReplyMarkup? markup);

    Task<IUrlAuthResult> RequestAsync(IRequestInput input, IInputPeer? peer, int? msgId, int? buttonId, string? url,
        string? inAppOrigin = null);

    Task<IUrlAuthResult> AcceptAsync(IRequestInput input, IInputPeer? peer, int? msgId, int? buttonId, string? url,
        bool writeAllowed, bool sharePhoneNumber = false, string? matchCode = null, IInputTonConnectOauthSession? grant = null);

    Task<bool> CheckMatchCodeAsync(IRequestInput input, string url, string matchCode);

    Task<bool> DeclineAsync(IRequestInput input, string url);
}

public class UrlAuthService(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IUserAppService userAppService,
    IUserConverterService userConverterService,
    IBotWriteAccessService botWriteAccessService,
    IEventBus eventBus,
    IWebAuthorizationStore? webAuthorizationStore = null,
    Wallets.WalletService? wallets = null) : IUrlAuthService, ITransientDependency
{
    public const string OAuthSessionCollection = "oauth_url_auth_sessions";
    private const string ButtonCollection = "bot-url-auth-buttons";

    public enum OAuthLinkKind
    {
        NotOAuth,
        Invalid,
        Valid
    }

    public async Task<IReplyMarkup?> NormalizeAsync(long senderUserId, IReplyMarkup? markup)
    {
        if (markup is not TReplyInlineMarkup inline ||
            !inline.Rows.OfType<TKeyboardInlineButtonRow>().Any(r =>
                r.Buttons.OfType<TKeyboardInlineButton>().Any(b => b.Type is TInputInlineButtonTypeUrlAuth)))
        {
            return markup;
        }

        var buttonId = 0;
        var rows = new TVector<IKeyboardInlineButtonRow>();
        foreach (var row in inline.Rows)
        {
            if (row is not TKeyboardInlineButtonRow buttonRow)
            {
                rows.Add(row);
                continue;
            }

            var buttons = new TVector<IKeyboardInlineButton>();
            foreach (var button in buttonRow.Buttons)
            {
                buttonId++;
                if (button is not TKeyboardInlineButton { Type: TInputInlineButtonTypeUrlAuth input } inlineBtn)
                {
                    buttons.Add(button);
                    continue;
                }

                // "Username of a bot, which will be used for user authorization. If not specified, the
                // current bot's username will be assumed."
                var authBotId = input.Bot switch
                {
                    TInputUser inputUser => inputUser.UserId,
                    _ => senderUserId
                };

                await mongoDatabase.GetCollection<BsonDocument>(ButtonCollection).UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", ButtonKey(senderUserId, input.Url)),
                    Builders<BsonDocument>.Update
                        .Set("SenderId", senderUserId)
                        .Set("Url", input.Url)
                        .Set("BotId", authBotId)
                        .Set("RequestWriteAccess", input.RequestWriteAccess),
                    new UpdateOptions { IsUpsert = true });

                buttons.Add(new TKeyboardInlineButton
                {
                    Text = inlineBtn.Text,
                    Style = inlineBtn.Style,
                    Type = new TInlineButtonTypeUrlAuth
                    {
                        FwdText = input.FwdText,
                        Url = input.Url,
                        ButtonId = buttonId
                    }
                });
            }

            rows.Add(new TKeyboardInlineButtonRow { Buttons = buttons });
        }

        return new TReplyInlineMarkup { Rows = rows };
    }

    public async Task<IUrlAuthResult> RequestAsync(IRequestInput input, IInputPeer? peer, int? msgId, int? buttonId,
        string? url, string? inAppOrigin = null)
    {
        string? normalizedOrigin = null;
        if (inAppOrigin != null)
        {
            if (!TryNormalizeOrigin(inAppOrigin, out normalizedOrigin))
            {
                RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
            }
        }

        if (peer == null && !string.IsNullOrEmpty(url))
        {
            var oauthKind = TryExtractOAuthToken(url, out var token);
            if (oauthKind == OAuthLinkKind.Invalid)
            {
                RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
            }

            if (oauthKind == OAuthLinkKind.Valid)
            {
                return await RequestOAuthAsync(input, token, normalizedOrigin);
            }

            return new TUrlAuthResultDefault();
        }

        var target = await ResolveButtonAsync(input, peer, msgId, buttonId);
        if (target == null)
        {
            return new TUrlAuthResultDefault();
        }

        var bot = await userAppService.GetAsync(target.BotId);
        return new TUrlAuthResultRequest
        {
            Bot = userConverterService.ToUser(input, bot),
            Domain = target.Domain,
            RequestWriteAccess = target.RequestWriteAccess && !await botWriteAccessService.CanSendAsync(input.UserId, target.BotId)
        };
    }

    public async Task<IUrlAuthResult> AcceptAsync(IRequestInput input, IInputPeer? peer, int? msgId, int? buttonId,
        string? url, bool writeAllowed, bool sharePhoneNumber = false, string? matchCode = null, IInputTonConnectOauthSession? grant = null)
    {
        if (peer == null && !string.IsNullOrEmpty(url))
        {
            var oauthKind = TryExtractOAuthToken(url, out var token);
            if (oauthKind == OAuthLinkKind.Invalid)
            {
                RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
            }

            if (oauthKind == OAuthLinkKind.Valid)
            {
                return await AcceptOAuthAsync(input, token, writeAllowed, sharePhoneNumber, matchCode, grant);
            }

            if (grant != null) RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
            return new TUrlAuthResultDefault();
        }

        if (grant != null) RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
        var target = await ResolveButtonAsync(input, peer, msgId, buttonId);
        if (target == null)
        {
            return new TUrlAuthResultDefault();
        }

        if (writeAllowed && target.RequestWriteAccess)
        {
            await GrantWriteAccessAndNotifyAsync(input, target.BotId, target.Domain);
        }

        if (webAuthorizationStore != null)
        {
            await webAuthorizationStore.RecordAsync(
                input.UserId,
                target.BotId,
                target.Domain,
                platform: input.DeviceType.ToString(),
                ip: input.ClientIp);
        }

        var user = await userAppService.GetAsync(input.UserId);
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["id"] = input.UserId.ToString(),
            ["first_name"] = user.FirstName,
            ["auth_date"] = DateTime.UtcNow.ToTimestamp().ToString()
        };
        if (!string.IsNullOrEmpty(user.LastName))
        {
            fields["last_name"] = user.LastName;
        }

        if (!string.IsNullOrEmpty(user.UserName))
        {
            fields["username"] = user.UserName;
        }

        fields["hash"] = Sign(fields, target.BotToken);

        var query = string.Join("&", fields.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        return new TUrlAuthResultAccepted { Url = AppendQueryParameters(target.Url, query) };
    }

    public async Task<bool> CheckMatchCodeAsync(IRequestInput input, string url, string matchCode)
    {
        var oauthKind = TryExtractOAuthToken(url, out var token);
        if (oauthKind != OAuthLinkKind.Valid)
        {
            RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
        }

        var session = await LoadPendingOAuthSessionAsync(token);
        if (session == null)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(matchCode))
        {
            return false;
        }

        var candidate = matchCode.Trim();
        var expected = TryGetString(session!, "expected_match_code");
        if (!string.IsNullOrWhiteSpace(expected))
        {
            return string.Equals(candidate, expected.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        var matchCodes = TryGetStringList(session!, "match_codes");
        if (matchCodes is { Count: > 0 })
        {
            return matchCodes.Any(c => string.Equals(c.Trim(), candidate, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    public async Task<bool> DeclineAsync(IRequestInput input, string url)
    {
        var oauthKind = TryExtractOAuthToken(url, out var token);
        if (oauthKind != OAuthLinkKind.Valid)
        {
            RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(OAuthSessionCollection);
        var filter = Builders<BsonDocument>.Filter.And(
            TokenFilter(token),
            PendingStatusFilter());

        var update = Builders<BsonDocument>.Update
            .Set("status", "declined")
            .Set("declined_by_user_id", input.UserId)
            .Set("declined_at", DateTime.UtcNow);

        await collection.UpdateOneAsync(filter, update);
        return true;
    }

    private async Task<IUrlAuthResult> RequestOAuthAsync(IRequestInput input, string token, string? normalizedOrigin)
    {
        var session = await LoadPendingOAuthSessionAsync(token);
        if (session == null)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        var allowedOrigin = TryGetString(session!, "allowed_origin");
        if (!string.IsNullOrWhiteSpace(allowedOrigin) && !string.IsNullOrWhiteSpace(normalizedOrigin))
        {
            if (!TryNormalizeOrigin(allowedOrigin, out var expectedOrigin) ||
                !string.Equals(normalizedOrigin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
            {
                RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
            }
        }

        var botId = TryGetInt64(session!, "bot_id");
        if (botId is not > 0)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        var bot = await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId.Value));
        if (bot == null || !bot.Bot || bot.IsDeleted == true)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        var domain = TryGetString(session!, "domain") ?? string.Empty;
        var requestWriteAccess = TryGetBool(session!, "request_write_access") &&
                                 !await botWriteAccessService.CanSendAsync(input.UserId, botId.Value);
        var requestPhoneNumber = TryGetBool(session!, "request_phone_number");
        var matchCodesFirst = TryGetBool(session!, "match_codes_first");
        var isApp = TryGetBool(session!, "is_app");
        var verifiedAppName = TryGetString(session!, "verified_app_name");
        var userIdHint = TryGetInt64(session!, "user_id_hint");

        var browser = TryGetString(session!, "browser");
        var platform = TryGetString(session!, "platform");
        var ip = TryGetString(session!, "ip");
        var region = TryGetString(session!, "region");
        var hasDeviceInfo = browser != null || platform != null || ip != null || region != null;

        var requestWallet = TryGetBool(session!, "request_wallet");
        var clientId = TryGetString(session!, "tc_client_id");
        long? sessionId = null;
        if (requestWallet)
        {
            if (wallets == null || clientId == null) RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
            sessionId = await wallets!.BeginOAuth(input, clientId!, domain);
            var saved = await mongoDatabase.GetCollection<BsonDocument>(OAuthSessionCollection).UpdateOneAsync(
                TokenFilter(token) & PendingStatusFilter(),
                Builders<BsonDocument>.Update.Set("tc_session_id", sessionId.Value));
            if (saved.MatchedCount == 0) WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        var matchCodesList = TryGetStringList(session!, "match_codes");
        TVector<string>? matchCodes = matchCodesList is { Count: > 0 }
            ? new TVector<string>(matchCodesList)
            : null;

        return new TUrlAuthResultRequest
        {
            Bot = userConverterService.ToUser(input, bot!),
            Domain = domain,
            RequestWriteAccess = requestWriteAccess,
            RequestPhoneNumber = requestPhoneNumber,
            RequestWallet = requestWallet,
            TcSessionId = sessionId,
            TcClientId = requestWallet ? clientId : null,
            MatchCodesFirst = matchCodesFirst && matchCodes != null,
            IsApp = isApp,
            Browser = hasDeviceInfo ? (browser ?? string.Empty) : null,
            Platform = hasDeviceInfo ? (platform ?? string.Empty) : null,
            Ip = hasDeviceInfo ? (ip ?? string.Empty) : null,
            Region = hasDeviceInfo ? (region ?? string.Empty) : null,
            MatchCodes = matchCodes,
            UserIdHint = userIdHint is > 0 ? userIdHint : null,
            VerifiedAppName = string.IsNullOrEmpty(verifiedAppName) ? null : verifiedAppName
        };
    }

    private async Task<IUrlAuthResult> AcceptOAuthAsync(IRequestInput input, string token, bool writeAllowed,
        bool sharePhoneNumber, string? matchCode, IInputTonConnectOauthSession? grant)
    {
        var session = await LoadPendingOAuthSessionAsync(token);
        if (session == null)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        var expectedMatchCode = TryGetString(session!, "expected_match_code");
        var matchCodes = TryGetStringList(session!, "match_codes");
        var requiresMatchCode = !string.IsNullOrWhiteSpace(expectedMatchCode) || matchCodes is { Count: > 0 };
        if (requiresMatchCode)
        {
            if (string.IsNullOrWhiteSpace(matchCode))
            {
                WebEventsExtraRpcErrors.MatchCodeInvalid.ThrowRpcError();
            }

            var candidate = matchCode!.Trim();
            var matched = !string.IsNullOrWhiteSpace(expectedMatchCode)
                ? string.Equals(candidate, expectedMatchCode.Trim(), StringComparison.OrdinalIgnoreCase)
                : matchCodes!.Any(c => string.Equals(c.Trim(), candidate, StringComparison.OrdinalIgnoreCase));

            if (!matched)
            {
                WebEventsExtraRpcErrors.MatchCodeInvalid.ThrowRpcError();
            }
        }

        var botId = TryGetInt64(session!, "bot_id");
        if (botId is not > 0)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        var bot = await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId.Value));
        if (bot == null || !bot.Bot || bot.IsDeleted == true)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        var requestWriteAccess = TryGetBool(session!, "request_write_access");
        var requestPhoneNumber = TryGetBool(session!, "request_phone_number");
        var domain = TryGetString(session!, "domain") ?? string.Empty;
        var redirectUrl = TryGetString(session!, "redirect_url");

        var requestWallet = TryGetBool(session!, "request_wallet");
        if (requestWallet != (grant != null) || (requestWallet && wallets == null))
            RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();

        var grantedWrite = writeAllowed && requestWriteAccess;
        var sharedPhone = sharePhoneNumber && requestPhoneNumber;

        string? sharedPhoneNumber = null;
        if (sharedPhone)
        {
            var user = await userAppService.GetAsync(input.UserId);
            sharedPhoneNumber = user.PhoneNumber;
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(OAuthSessionCollection);
        var atomicFilter = Builders<BsonDocument>.Filter.And(
            TokenFilter(token),
            PendingStatusFilter());

        if (requestWallet)
        {
            // Reserve this login before releasing the encrypted connect event to the dApp.
            var sessionId = TryGetInt64(session!, "tc_session_id");
            var clientId = TryGetString(session!, "tc_client_id");
            if (sessionId == null || clientId == null) RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
            var filter = Builders<BsonDocument>.Filter;
            var reservation = Guid.NewGuid().ToString("N");
            var reserved = await collection.UpdateOneAsync(atomicFilter & filter.Eq("tc_session_id", sessionId) &
                filter.Eq("tc_client_id", clientId), Builders<BsonDocument>.Update
                .Set("status", "connecting").Set("tc_reservation", reservation));
            if (reserved.ModifiedCount != 1) WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
            atomicFilter = TokenFilter(token) & filter.Eq("status", "connecting") & filter.Eq("tc_reservation", reservation);
            try
            {
                await wallets!.AcceptOAuth(input, botId.Value, domain, clientId!, sessionId, grant);
            }
            catch
            {
                await collection.UpdateOneAsync(atomicFilter, Builders<BsonDocument>.Update
                    .Set("status", "pending").Unset("tc_reservation"));
                throw;
            }
        }

        var update = Builders<BsonDocument>.Update
            .Unset("tc_reservation")
            .Set("status", "accepted")
            .Set("accepted_by_user_id", input.UserId)
            .Set("accepted_at", DateTime.UtcNow)
            .Set("write_allowed", grantedWrite)
            .Set("phone_shared", sharedPhone);

        if (!string.IsNullOrEmpty(sharedPhoneNumber))
        {
            update = update.Set("shared_phone_number", sharedPhoneNumber);
        }

        if (!string.IsNullOrWhiteSpace(matchCode))
        {
            update = update.Set("matched_code", matchCode.Trim());
        }

        var updated = await collection.FindOneAndUpdateAsync(atomicFilter, update);
        if (updated == null)
        {
            WebEventsExtraRpcErrors.UrlExpired.ThrowRpcError();
        }

        if (grantedWrite)
        {
            await GrantWriteAccessAndNotifyAsync(input, botId.Value, domain);
        }

        if (webAuthorizationStore != null)
        {
            await webAuthorizationStore.RecordAsync(
                input.UserId,
                botId.Value,
                domain,
                browser: TryGetString(session!, "browser"),
                platform: TryGetString(session!, "platform") ?? input.DeviceType.ToString(),
                ip: TryGetString(session!, "ip") ?? input.ClientIp,
                region: TryGetString(session!, "region"));
        }

        return new TUrlAuthResultAccepted
        {
            Url = string.IsNullOrWhiteSpace(redirectUrl) ? null : redirectUrl
        };
    }

    private async Task GrantWriteAccessAndNotifyAsync(IRequestInput input, long botId, string domain)
    {
        await botWriteAccessService.GrantAsync(input.UserId, botId);

        var action = new TMessageActionBotAllowed
        {
            Domain = string.IsNullOrEmpty(domain) ? null : domain
        };
        await eventBus.PublishAsync(new SendWebViewMessageCommandEvent(
            input.UserId,
            input.PermAuthKeyId,
            input.Layer,
            new Peer(PeerType.User, botId),
            string.Empty,
            Random.Shared.NextInt64(),
            SendMessageType.MessageService,
            MessageType.Text,
            MessageActionBytes: action.ToBytes()));
    }

    private async Task<BsonDocument?> LoadPendingOAuthSessionAsync(string token)
    {
        var collection = mongoDatabase.GetCollection<BsonDocument>(OAuthSessionCollection);
        var doc = await collection.Find(TokenFilter(token)).FirstOrDefaultAsync();
        if (doc == null)
        {
            return null;
        }

        var status = TryGetString(doc, "status");
        if (!string.IsNullOrEmpty(status) && !string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var expiresAt = TryGetDateTimeUtc(doc, "expires_at");
        if (expiresAt.HasValue && expiresAt.Value <= DateTime.UtcNow)
        {
            return null;
        }

        return doc;
    }

    private static FilterDefinition<BsonDocument> TokenFilter(string token) =>
        Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("token", token),
            Builders<BsonDocument>.Filter.Eq("_id", token));

    private static FilterDefinition<BsonDocument> PendingStatusFilter() =>
        Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("status", "pending"),
            Builders<BsonDocument>.Filter.Exists("status", false),
            Builders<BsonDocument>.Filter.Eq("status", BsonNull.Value));

    /// <summary>
    /// Parses Telegram OAuth deep links:
    /// <list type="bullet">
    ///   <item><c>https://t.me/oauth?startapp=&lt;token&gt;</c> (also <c>telegram.me</c>, <c>telegram.dog</c>)</item>
    ///   <item><c>tg://oauth?token=&lt;token&gt;</c></item>
    ///   <item><c>tg://resolve?domain=oauth&amp;startapp=&lt;token&gt;</c></item>
    /// </list>
    /// </summary>
    internal static OAuthLinkKind TryExtractOAuthToken(string? url, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            return OAuthLinkKind.NotOAuth;
        }

        var trimmed = url.Trim();
        var hashIdx = trimmed.IndexOf('#');
        if (hashIdx >= 0)
        {
            trimmed = trimmed[..hashIdx];
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return OAuthLinkKind.NotOAuth;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        var query = ParseQueryString(uri.Query);

        if (scheme == "tg")
        {
            if (host == "oauth")
            {
                if (TryGetNonEmptyQueryParam(query, "token", out token) ||
                    TryGetNonEmptyQueryParam(query, "startapp", out token))
                {
                    return OAuthLinkKind.Valid;
                }

                return OAuthLinkKind.Invalid;
            }

            if (host == "resolve" &&
                query.TryGetValue("domain", out var domainVal) &&
                string.Equals(domainVal, "oauth", StringComparison.OrdinalIgnoreCase))
            {
                if (TryGetNonEmptyQueryParam(query, "startapp", out token) ||
                    TryGetNonEmptyQueryParam(query, "token", out token))
                {
                    return OAuthLinkKind.Valid;
                }

                return OAuthLinkKind.Invalid;
            }

            return OAuthLinkKind.NotOAuth;
        }

        if ((scheme == "https" || scheme == "http") &&
            (host == "t.me" || host == "telegram.me" || host == "telegram.dog"))
        {
            var path = uri.AbsolutePath.Trim('/');
            if (string.Equals(path, "oauth", StringComparison.OrdinalIgnoreCase))
            {
                if (TryGetNonEmptyQueryParam(query, "startapp", out token) ||
                    TryGetNonEmptyQueryParam(query, "token", out token))
                {
                    return OAuthLinkKind.Valid;
                }

                return OAuthLinkKind.Invalid;
            }
        }

        return OAuthLinkKind.NotOAuth;
    }

    internal static bool TryNormalizeOrigin(string? origin, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(origin))
        {
            return false;
        }

        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if ((uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            (uri.AbsolutePath != string.Empty && uri.AbsolutePath != "/"))
        {
            return false;
        }

        normalized = $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority.ToLowerInvariant()}";
        return true;
    }

    /// <summary>
    /// Appends <paramref name="query"/> parameters to <paramref name="url"/> before any <c>#fragment</c>.
    /// </summary>
    internal static string AppendQueryParameters(string url, string query)
    {
        var hashIndex = url.IndexOf('#');
        var basePart = hashIndex >= 0 ? url[..hashIndex] : url;
        var fragmentPart = hashIndex >= 0 ? url[hashIndex..] : string.Empty;
        var separator = basePart.Contains('?') ? '&' : '?';
        return basePart + separator + query + fragmentPart;
    }

    /// <summary>
    /// The Login Widget signature: hex HMAC-SHA-256 of the sorted "key=value" lines, keyed with
    /// SHA-256 of the bot token.
    /// </summary>
    internal static string Sign(IReadOnlyDictionary<string, string> fields, string botToken)
    {
        var dataCheckString = string.Join("\n", fields
            .Where(p => p.Key != "hash")
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key}={p.Value}"));
        var secret = SHA256.HashData(Encoding.UTF8.GetBytes(botToken));
        return Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(dataCheckString)));
    }

    /// <summary>"The domain of the url must be the same as the domain linked with the bot."</summary>
    internal static bool DomainMatches(string url, string domain) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        (uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    private async Task<UrlAuthTarget?> ResolveButtonAsync(IRequestInput input, IInputPeer? inputPeer, int? msgId,
        int? buttonId)
    {
        if (inputPeer == null || msgId is not > 0 || buttonId == null)
        {
            return null;
        }

        await accessHashHelper.CheckAccessHashAsync(input, inputPeer);

        var peer = peerHelper.GetPeer(inputPeer, input.UserId);
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var message = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(ownerPeerId, msgId.Value).Value));
        var markup = message?.ReplyMarkup2;
        if (markup == null && message?.ReplyMarkup is { Length: > 0 } bytes)
        {
            var buffer = new ReadOnlyMemory<byte>(bytes);
            markup = buffer.Read<IReplyMarkup>();
        }

        var button = (markup as TReplyInlineMarkup)?.Rows.OfType<TKeyboardInlineButtonRow>()
            .SelectMany(p => p.Buttons)
            .OfType<TKeyboardInlineButton>()
            .Select(p => p.Type)
            .OfType<TInlineButtonTypeUrlAuth>()
            .FirstOrDefault(p => p.ButtonId == buttonId);
        if (message == null || button == null)
        {
            return null;
        }

        var stored = await mongoDatabase.GetCollection<BsonDocument>(ButtonCollection)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", ButtonKey(message.SenderPeerId, button.Url)))
            .FirstOrDefaultAsync();
        var botId = stored != null ? TryGetInt64(stored, "BotId") ?? message.SenderPeerId : message.SenderPeerId;
        var requestWriteAccess = stored != null && TryGetBool(stored, "RequestWriteAccess");

        var botState = await mongoDatabase.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(Builders<BsonDocument>.Filter.Eq("BotUserId", botId)).FirstOrDefaultAsync();
        var domain = botState != null ? TryGetString(botState, "Domain") : null;
        var token = botState != null ? TryGetString(botState, "Token") : null;

        // Without a linked domain, or for another website, the button is an ordinary link.
        if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(token) || !DomainMatches(button.Url, domain))
        {
            return null;
        }

        return new UrlAuthTarget(botId, domain, token, button.Url, requestWriteAccess);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        var trimmed = query.StartsWith('?') ? query[1..] : query;
        foreach (var segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            if (eq < 0)
            {
                result[Uri.UnescapeDataString(segment)] = string.Empty;
            }
            else
            {
                var key = Uri.UnescapeDataString(segment[..eq]);
                var val = Uri.UnescapeDataString(segment[(eq + 1)..]);
                result[key] = val;
            }
        }

        return result;
    }

    private static bool TryGetNonEmptyQueryParam(Dictionary<string, string> query, string name, out string value)
    {
        if (query.TryGetValue(name, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw.Trim();
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string? TryGetString(BsonDocument doc, string name) =>
        doc.TryGetValue(name, out var val) && val.IsString ? val.AsString : null;

    private static bool TryGetBool(BsonDocument doc, string name) =>
        doc.TryGetValue(name, out var val) && val.IsBoolean && val.AsBoolean;

    private static long? TryGetInt64(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var val) || val.IsBsonNull)
        {
            return null;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => null
        };
    }

    private static DateTime? TryGetDateTimeUtc(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var val) || val.IsBsonNull)
        {
            return null;
        }

        return val.BsonType switch
        {
            BsonType.DateTime => val.ToUniversalTime(),
            BsonType.Int64 => DateTimeOffset.FromUnixTimeSeconds(val.AsInt64).UtcDateTime,
            BsonType.Int32 => DateTimeOffset.FromUnixTimeSeconds(val.AsInt32).UtcDateTime,
            BsonType.Double => DateTimeOffset.FromUnixTimeSeconds((long)val.AsDouble).UtcDateTime,
            _ => null
        };
    }

    private static List<string>? TryGetStringList(BsonDocument doc, string name)
    {
        if (!doc.TryGetValue(name, out var val) || !val.IsBsonArray)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in val.AsBsonArray)
        {
            if (item.IsString && !string.IsNullOrWhiteSpace(item.AsString))
            {
                list.Add(item.AsString);
            }
        }

        return list;
    }

    private static string ButtonKey(long senderUserId, string url) =>
        $"{senderUserId}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))}";

    private sealed record UrlAuthTarget(long BotId, string Domain, string BotToken, string Url, bool RequestWriteAccess);
}
