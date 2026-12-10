using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Help;
using MyTelegram.Messenger.Services.WebPages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Get recently used <code>t.me</code> links. When installing official applications from "Download Telegram" buttons present in <a href="https://t.me/">t.me</a> pages, a referral parameter is passed to applications after installation.<br/>
/// If, after downloading the application, the user creates a new account (instead of logging into an existing one), the referral parameter should be imported using this method, which returns the <a href="https://t.me/">t.me</a> pages the user recently opened, before installing Telegram.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getRecentMeUrls"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetRecentMeUrlsHandler(
    IRecentMeUrlStore recentMeUrlStore,
    IMongoDatabase mongoDatabase,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? serverOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetRecentMeUrls, MyTelegram.Schema.Help.IRecentMeUrls>
{
    private const string UsernameReadModelCollection = "eventflow-usernamereadmodel";

    protected override async Task<IRecentMeUrls> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestGetRecentMeUrls obj)
    {
        var referer = (obj.Referer ?? string.Empty).Trim();
        var docs = (await recentMeUrlStore.GetAsync(input.UserId, referer)).ToList();

        // If the caller supplied a non-empty referer that isn't yet persisted for this user,
        // try resolving it as a t.me username/link and persist it in recent_me_urls.
        if (!string.IsNullOrEmpty(referer) && docs.Count == 0)
        {
            var resolved = await TryBuildFromRefererAsync(input.UserId, referer);
            if (resolved != null)
            {
                await recentMeUrlStore.RecordAsync(resolved);
                docs.Add(resolved);
            }
        }

        var urls = new TVector<IRecentMeUrl>();
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in docs)
        {
            if (string.IsNullOrWhiteSpace(doc.Url) || !seenUrls.Add(doc.Url))
            {
                continue;
            }

            switch (doc.Type.ToLowerInvariant())
            {
                case "user" when doc.PeerId is > 0:
                    urls.Add(new TRecentMeUrlUser
                    {
                        Url = doc.Url,
                        UserId = doc.PeerId.Value
                    });
                    userIds.Add(doc.PeerId.Value);
                    break;

                case "chat" or "channel" when doc.PeerId is > 0:
                    urls.Add(new TRecentMeUrlChat
                    {
                        Url = doc.Url,
                        ChatId = doc.PeerId.Value
                    });
                    channelIds.Add(doc.PeerId.Value);
                    break;

                case "chat_invite":
                    urls.Add(new TRecentMeUrlChatInvite
                    {
                        Url = doc.Url,
                        ChatInvite = new TChatInvite
                        {
                            Title = string.IsNullOrWhiteSpace(doc.ChatTitle) ? doc.Url : doc.ChatTitle,
                            ParticipantsCount = Math.Max(0, doc.ParticipantsCount ?? 0),
                            Channel = doc.IsBroadcast || doc.IsMegagroup,
                            Broadcast = doc.IsBroadcast,
                            Public = doc.IsPublic,
                            Megagroup = doc.IsMegagroup,
                            Photo = new TPhotoEmpty()
                        }
                    });
                    break;

                default:
                    urls.Add(new TRecentMeUrlUnknown { Url = doc.Url });
                    break;
            }
        }

        var chats = channelIds.Count == 0
            ? new List<IChat>()
            : await chatConverterService.GetChannelListAsync(input, channelIds.ToList()) ?? [];

        var users = userIds.Count == 0
            ? new List<TUser>()
            : await userConverterService.GetUserListAsync(input, userIds.ToList()) ?? [];

        return new TRecentMeUrls
        {
            Urls = urls,
            Chats = new TVector<IChat>(chats),
            Users = new TVector<IUser>(users.Cast<IUser>())
        };
    }

    private async Task<RecentMeUrlDocument?> TryBuildFromRefererAsync(long userId, string referer)
    {
        var slug = ExtractSlug(referer);
        if (string.IsNullOrEmpty(slug))
        {
            return null;
        }

        var usernames = mongoDatabase.GetCollection<BsonDocument>(UsernameReadModelCollection);
        var filter = Builders<BsonDocument>.Filter.Eq("UserName", slug);
        var doc = await usernames.Find(filter).FirstOrDefaultAsync();
        if (doc == null || !doc.Contains("PeerId") || !doc.Contains("PeerType"))
        {
            return null;
        }

        var peerId = doc["PeerId"].ToInt64();
        var peerType = (PeerType)doc["PeerType"].ToInt32();
        var type = peerType switch
        {
            PeerType.User => "user",
            PeerType.Channel or PeerType.Chat => "channel",
            _ => "unknown"
        };

        var joinChatDomain = serverOptions?.CurrentValue.JoinChatDomain;
        TelegramLinkDomainHelper.TryGetConfiguredUri(joinChatDomain, out var configuredUri);
        var url = referer.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                  || referer.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? referer
            : $"{configuredUri.Authority}/{slug}";

        return new RecentMeUrlDocument
        {
            Id = $"{userId}:{referer}:{url}",
            UserId = userId,
            Referer = referer,
            Url = url,
            Type = type,
            PeerId = peerId,
            Date = CurrentDate
        };
    }

    private string? ExtractSlug(string referer)
    {
        var trimmed = referer.Trim();
        var joinChatDomain = serverOptions?.CurrentValue.JoinChatDomain;
        TelegramLinkDomainHelper.TryGetConfiguredUri(joinChatDomain, out var configuredUri);
        var authority = configuredUri.Authority;

        var prefixes = new[]
        {
            $"https://{authority}/",
            $"http://{authority}/",
            $"{authority}/"
        };

        var matched = false;
        foreach (var prefix in prefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..];
                matched = true;
                break;
            }
        }

        if (!matched)
        {
            return null;
        }

        var endIdx = trimmed.IndexOfAny(['/', '?', '#']);
        var slug = (endIdx >= 0 ? trimmed[..endIdx] : trimmed).Trim();
        return string.IsNullOrEmpty(slug) || slug.StartsWith('+') ? null : slug;
    }
}
