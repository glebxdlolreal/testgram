using System.Collections.Concurrent;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Services.Takeout;

/// <summary>
/// Collects personal account data that does not have a dedicated Takeout RPC method (IP history,
/// additional usernames, birthday, personal channel, dialog folders, blocklist, saved ringtones,
/// wallpapers, business links, global privacy settings) into a UTF-8 JSON document for
/// <c>inputTakeoutFileLocation</c>.
/// </summary>
public sealed class TakeoutOtherDataService(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IBlockCacheAppService blockCacheAppService)
    : ITakeoutOtherDataService, ISingletonDependency
{
    private sealed record CachedPayload(byte[]? Data, int Mtime, DateTime CachedAtUtc);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private const int MaxCacheEntries = 512;

    private readonly ConcurrentDictionary<(long UserId, long TakeoutId), CachedPayload> _cache = new();

    public async Task<TakeoutOtherDataChunk?> ReadChunkAsync(long userId, long takeoutId, long offset, int limit)
    {
        var key = (userId, takeoutId);
        var nowUtc = DateTime.UtcNow;

        if (!_cache.TryGetValue(key, out var cached) || (nowUtc - cached.CachedAtUtc) > CacheTtl)
        {
            var data = await BuildPayloadAsync(userId);
            var mtime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            cached = new CachedPayload(data, mtime, nowUtc);
            if (_cache.Count >= MaxCacheEntries)
            {
                PruneExpired(nowUtc);
            }

            _cache[key] = cached;
        }

        if (cached.Data == null || cached.Data.Length == 0)
        {
            return null;
        }

        if (offset >= cached.Data.Length)
        {
            return new TakeoutOtherDataChunk([], cached.Mtime);
        }

        var count = (int)Math.Min(limit, cached.Data.Length - offset);
        var slice = new byte[count];
        Buffer.BlockCopy(cached.Data, (int)offset, slice, 0, count);
        return new TakeoutOtherDataChunk(slice, cached.Mtime);
    }

    public void Invalidate(long userId, long takeoutId)
    {
        _cache.TryRemove((userId, takeoutId), out _);
    }

    private void PruneExpired(DateTime nowUtc)
    {
        foreach (var entry in _cache)
        {
            if ((nowUtc - entry.Value.CachedAtUtc) > CacheTtl)
            {
                _cache.TryRemove(entry.Key, out _);
            }
        }
    }

    private async Task<byte[]?> BuildPayloadAsync(long userId)
    {
        var user = await userAppService.GetAsync((long?)userId);
        var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(userId));
        var filters = await queryProcessor.ProcessAsync(new GetDialogFiltersQuery(userId));
        var globalPrivacy = await queryProcessor.ProcessAsync(new GetGlobalPrivacySettingsQuery(userId));
        var blocked = await blockCacheAppService.GetBlockedAsync(userId, 0, 1000, myStoriesFrom: false);

        var ringtones = await mongoDatabase.GetCollection<BsonDocument>("saved_ringtones")
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .Project(Builders<BsonDocument>.Projection.Include("DocumentId").Include("Date"))
            .ToListAsync();

        var wallpapers = await mongoDatabase.GetCollection<BsonDocument>("user_wallpapers")
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("UserId", userId),
                Builders<BsonDocument>.Filter.Ne("Removed", true)))
            .Project(Builders<BsonDocument>.Projection.Include("WallPaperId").Include("Slug"))
            .ToListAsync();

        var businessLinks = await mongoDatabase.GetCollection<BsonDocument>("businesschatlinks")
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .Project(Builders<BsonDocument>.Projection.Include("Slug").Include("Title").Include("Message"))
            .ToListAsync();

        var ips = devices
            .Where(d => !string.IsNullOrWhiteSpace(d.Ip))
            .GroupBy(d => d.Ip, StringComparer.Ordinal)
            .Select(g => new { Ip = g.Key, LastActive = g.Max(x => x.DateActive) })
            .OrderByDescending(x => x.LastActive)
            .ThenBy(x => x.Ip, StringComparer.Ordinal)
            .ToList();

        var extraUsernames = (user?.Usernames ?? [])
            .Where(u => !string.IsNullOrEmpty(u.Username))
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hasBirthday = user?.Birthday != null;
        var hasPersonalChannel = user?.PersonalChannelId is > 0;
        var hasFolders = filters.Count > 0;
        var hasBlocked = blocked.Items.Count > 0;
        var hasRingtones = ringtones.Count > 0;
        var hasWallpapers = wallpapers.Count > 0;
        var hasBusinessLinks = businessLinks.Count > 0;
        var hasGlobalPrivacy = globalPrivacy != null && (
            globalPrivacy.ArchiveAndMuteNewNoncontactPeers ||
            globalPrivacy.KeepArchivedUnmuted ||
            globalPrivacy.KeepArchivedFolders ||
            globalPrivacy.HideReadMarks ||
            globalPrivacy.NewNoncontactPeersRequirePremium ||
            globalPrivacy.NoncontactPeersPaidStars is > 0 ||
            globalPrivacy.DisplayGiftsButton ||
            globalPrivacy.DisallowUnlimitedStargifts ||
            globalPrivacy.DisallowLimitedStargifts ||
            globalPrivacy.DisallowUniqueStargifts ||
            globalPrivacy.DisallowPremiumGifts ||
            globalPrivacy.DisallowStargiftsFromChannels);

        if (ips.Count == 0 &&
            extraUsernames.Count == 0 &&
            !hasBirthday &&
            !hasPersonalChannel &&
            !hasFolders &&
            !hasBlocked &&
            !hasRingtones &&
            !hasWallpapers &&
            !hasBusinessLinks &&
            !hasGlobalPrivacy)
        {
            return null;
        }

        using var ms = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();

            if (ips.Count > 0)
            {
                writer.WriteStartArray("ips");
                foreach (var entry in ips)
                {
                    writer.WriteStartObject();
                    writer.WriteString("ip", entry.Ip);
                    writer.WriteNumber("date", entry.LastActive);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (extraUsernames.Count > 0)
            {
                writer.WriteStartArray("usernames");
                foreach (var u in extraUsernames)
                {
                    writer.WriteStartObject();
                    writer.WriteString("username", u.Username);
                    writer.WriteBoolean("active", u.Active);
                    writer.WriteBoolean("editable", u.Editable);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (hasBirthday)
            {
                writer.WriteStartObject("birthday");
                writer.WriteNumber("day", user!.Birthday!.Day);
                writer.WriteNumber("month", user.Birthday.Month);
                if (user.Birthday.Year.HasValue)
                {
                    writer.WriteNumber("year", user.Birthday.Year.Value);
                }

                writer.WriteEndObject();
            }

            if (hasPersonalChannel)
            {
                writer.WriteNumber("personal_channel_id", user!.PersonalChannelId!.Value);
            }

            if (hasFolders)
            {
                writer.WriteStartArray("dialog_folders");
                foreach (var f in filters.OrderBy(x => x.Filter.Id))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("id", f.Filter.Id);
                    writer.WriteString("title", f.Filter.Title?.Text ?? string.Empty);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (hasBlocked)
            {
                writer.WriteStartArray("blocked_peers");
                foreach (var item in blocked.Items.OrderByDescending(x => x.Date).ThenBy(x => x.TargetPeerId))
                {
                    writer.WriteStartObject();
                    writer.WriteString("peer_type", item.TargetPeerType.ToString().ToLowerInvariant());
                    writer.WriteNumber("peer_id", item.TargetPeerId);
                    writer.WriteNumber("date", item.Date);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (hasGlobalPrivacy)
            {
                writer.WriteStartObject("global_privacy_settings");
                writer.WriteBoolean("archive_and_mute_new_noncontact_peers", globalPrivacy!.ArchiveAndMuteNewNoncontactPeers);
                writer.WriteBoolean("keep_archived_unmuted", globalPrivacy.KeepArchivedUnmuted);
                writer.WriteBoolean("keep_archived_folders", globalPrivacy.KeepArchivedFolders);
                writer.WriteBoolean("hide_read_marks", globalPrivacy.HideReadMarks);
                writer.WriteBoolean("new_noncontact_peers_require_premium", globalPrivacy.NewNoncontactPeersRequirePremium);
                if (globalPrivacy.NoncontactPeersPaidStars is > 0)
                {
                    writer.WriteNumber("noncontact_peers_paid_stars", globalPrivacy.NoncontactPeersPaidStars.Value);
                }

                writer.WriteEndObject();
            }

            if (hasRingtones)
            {
                writer.WriteStartArray("saved_ringtones");
                foreach (var r in ringtones)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("document_id", ReadInt64(r, "DocumentId"));
                    writer.WriteNumber("date", ReadInt32(r, "Date"));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (hasWallpapers)
            {
                writer.WriteStartArray("saved_wallpapers");
                foreach (var w in wallpapers)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("id", ReadInt64(w, "WallPaperId"));
                    if (w.TryGetValue("Slug", out var slugVal) && slugVal.IsString)
                    {
                        writer.WriteString("slug", slugVal.AsString);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (hasBusinessLinks)
            {
                writer.WriteStartArray("business_chat_links");
                foreach (var b in businessLinks)
                {
                    writer.WriteStartObject();
                    if (b.TryGetValue("Slug", out var slugVal) && slugVal.IsString)
                    {
                        writer.WriteString("slug", slugVal.AsString);
                    }

                    if (b.TryGetValue("Title", out var titleVal) && titleVal.IsString)
                    {
                        writer.WriteString("title", titleVal.AsString);
                    }

                    if (b.TryGetValue("Message", out var msgVal) && msgVal.IsString)
                    {
                        writer.WriteString("message", msgVal.AsString);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0L;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0L
        };
    }

    private static int ReadInt32(BsonDocument doc, string field) => (int)ReadInt64(doc, field);
}
