using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Services;

internal sealed class WebBrowserPreferences
{
    public long Id { get; set; }
    public long Revision { get; set; }
    public bool External { get; set; }
    public bool CloseButton { get; set; } = true;
    public List<string> ExternalDomains { get; set; } = [];
    public List<string> InAppDomains { get; set; } = [];

    // Store only the host, never paths, query strings or fragments from visited URLs.
    private static TWebDomainException ExceptionFor(string domain) => new()
    {
        Domain = domain, Title = domain, Url = $"https://{domain}/"
    };

    public TWebBrowserSettings ToSettings()
    {
        var result = new TWebBrowserSettings
        {
            OpenExternalBrowser = External,
            DisplayCloseButton = CloseButton,
            ExternalExceptions = [.. ExternalDomains.Select(ExceptionFor)],
            InappExceptions = [.. InAppDomains.Select(ExceptionFor)]
        };
        result.Hash = VectorHashHelper.ComputeNonZeroHash(result.ToBytes()!.Select(b => (long)b));
        return result;
    }

    public TUpdateWebBrowserException Toggle(RequestToggleWebBrowserSettingsException request)
    {
        var url = request.Url?.Trim() ?? "";
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
            uri.IdnHost.Length > 254 || Uri.CheckHostName(uri.IdnHost) == UriHostNameType.Unknown)
            RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();

        var domain = uri!.IdnHost.TrimEnd('.').ToLowerInvariant();
        var external = request.OpenExternalBrowser;
        if (!request.Delete && external == null)
            RpcErrors.RpcErrors400.SettingsInvalid.ThrowRpcError();

        if (!request.Delete || external != false) ExternalDomains.Remove(domain);
        if (!request.Delete || external != true) InAppDomains.Remove(domain);
        if (!request.Delete)
        {
            var list = external == true ? ExternalDomains : InAppDomains;
            if (list.Count >= 100)
                new RpcError(400, "WEB_BROWSER_EXCEPTIONS_TOO_MUCH").ThrowRpcError();
            list.Add(domain);
        }
        return new TUpdateWebBrowserException
        {
            Delete = request.Delete, OpenExternalBrowser = external, Exception = ExceptionFor(domain)
        };
    }

    public IEnumerable<IUpdate> Clear()
    {
        var removals = ExternalDomains.Concat(InAppDomains)
            .Select(domain => new TUpdateWebBrowserException { Delete = true, Exception = ExceptionFor(domain) })
            .ToArray();
        ExternalDomains.Clear();
        InAppDomains.Clear();
        return removals;
    }
}

internal sealed class WebBrowserSettingsService(IMongoDatabase database, IObjectMessageSender sender) : ITransientDependency
{
    private readonly IMongoCollection<WebBrowserPreferences> _settings =
        database.GetCollection<WebBrowserPreferences>("web_browser_settings");

    private async Task<WebBrowserPreferences> LoadAsync(long userId) =>
        await _settings.Find(x => x.Id == userId).FirstOrDefaultAsync() ?? new WebBrowserPreferences { Id = userId };

    public async Task<IWebBrowserSettings> GetAsync(long userId, long hash)
    {
        var settings = (await LoadAsync(userId)).ToSettings();
        return settings.Hash == hash ? new TWebBrowserSettingsNotModified() : settings;
    }

    public async Task<(TWebBrowserSettings Settings, TUpdates Updates)> ChangeAsync(
        IRequestInput input, Func<WebBrowserPreferences, IEnumerable<IUpdate>> change)
    {
        // A concurrent session can change either list or the flags between read and write.
        while (true)
        {
            var state = await LoadAsync(input.UserId);
            var revision = state.Revision++;
            var updates = new TUpdates
            {
                Updates = [.. change(state)], Users = [], Chats = [], Seq = 0,
                Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            try
            {
                var write = await _settings.ReplaceOneAsync(x => x.Id == input.UserId && x.Revision == revision,
                    state, new ReplaceOptions { IsUpsert = revision == 0 });
                if (write.MatchedCount == 0 && write.UpsertedId == null) continue;
            }
            catch (MongoWriteException ex) when (revision == 0 && ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                continue;
            }
            if (updates.Updates.Count != 0)
                await sender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), updates, excludeAuthKeyId: input.PermAuthKeyId);
            return (state.ToSettings(), updates);
        }
    }
}
