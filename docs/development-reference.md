# Testgram Development Guide

Self-hosted C# Telegram server (fork of MyTelegram). MTProto 2.0, API Layer 237.

**Stack:** .NET 10, CQRS + Event Sourcing (EventFlow), MongoDB, RabbitMQ, Redis, MinIO, Coturn
**Solution:** `source/MyTelegram.slnx` · **Tests:** `source/test/*`

---

## Critical Rules

### NO STUBS
**NEVER write stubs unless explicitly asked to.** If a feature needs missing infrastructure
(CDN, FileServer, WebProxy) — **say so and ask**, do not return a dummy:

```csharp
// ❌ FORBIDDEN without an explicit "make a stub"
return Array.Empty<byte>();
return new TVector<IFileHash>();          // empty list for no reason
throw new NotImplementedException();
_logger.LogWarning("not implemented");    // + returning a default
```

An honest question beats a silent dummy.

### Security
- **ALWAYS** take the userId from the token: `input.UserId` — never from the request (`obj.UserId` is client-forgeable)
- **ALWAYS** validate input and the access hash
- **NEVER** commit `.env` / secrets; **NEVER** use public STUN servers in production

### Data integrity
- **NEVER** write to `eventflow-*` collections directly — only through aggregates/events
- **NEVER** skip emitting an event in an aggregate
- **ALWAYS** use `RpcErrors...ThrowRpcError()` instead of `throw new Exception`
- **ALWAYS** initialize `TVector<T>` — null crashes the client

### Throwaway scripts go in a temp directory, not in `scripts/`
`scripts/` is for tooling the project keeps: seeders and the checked-in verification scripts. A probe
written to check one change, a one-off query, a scratch Python file — write it to a temp directory
(`$TMPDIR`, `/tmp`, or the agent's own job temp dir) and **do not commit it**. Committing it leaves a
script nobody maintains next to the ones that are actually run, and the next person cannot tell them
apart.

If a probe turns out to be worth keeping — it covers a whole surface, it is idempotent, its usage is
documented here — say so and ask before adding it to `scripts/`.

---

## Project Structure

```
source/src/
├── MyTelegram.Messenger/              # Business logic
│   ├── Handlers/LatestLayer/<Category>/  # RPC handlers (NEW ONES GO HERE)
│   ├── Services/                      # Application services
│   └── Converters/                    # Entity → TL mappers
├── MyTelegram.Schema/                 # TL entities (AUTO-GENERATED, do not edit)
├── MyTelegram.Domain/                 # Aggregates and events
├── MyTelegram.GatewayServer/          # MTProto gateway
└── MyTelegram.QueryHandlers.MongoDB/  # Read-model queries

build/docker/    # build scripts      docker/compose/  # compose stack      docs/  # guides
```

---

## Implementation Workflow

### 1. Research (mandatory, do not skip)
- `/schema-jppgr-am search <method>` — constructor ID and signature
- https://corefork.telegram.org/method/<method> — official documentation
- https://github.com/tdlib/td — reference implementation for complex features
- https://github.com/DrKLO/Telegram — client behaviour/UX
- Web search: Google Custom Search API or Yandex XML API (the built-in WebSearch is limited)

### 2. Implementation
Services via the constructor: `IMongoDatabase`, `IUserAppService`, `IMessageAppService`,
`IPeerHelper`, `IQueryProcessor`, `ILogger<T>`.

### 3. Verify
`dotnet test` → rebuild the image → test with the **official** client (not a custom one) →
check the logs and the data in MongoDB.

**Anything the client renders is verified against the official Telegram service, not against the
logs.** "Prod" here always means **real Telegram** (`api.telegram.org`, DC `149.154.167.51`) — never
this deployment. Call every method the surface uses on this server *and* on real Telegram with
`hash = 0`, diff the counts, then the contents; follow each returned id through
`getCustomEmojiDocuments`/`getStickerSet` to a real `upload.getFile`; re-quote every hash and check it
comes back `*NotModified` and is never 0. A method answering successfully is not evidence the client
can draw it — an empty list and a zero hash look identical to healthy in every log. Probing recipes,
including the authorized Telethon session for each side: "Emoji categories and animated emoji" below.

---

## Handler Pattern

```csharp
namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get sticker set by ID or short name.
/// See https://corefork.telegram.org/method/messages.getStickerSet
/// </summary>
internal sealed class GetStickerSetHandler(
    IMongoDatabase database,
    ILogger<GetStickerSetHandler> logger)
    : RpcResultObjectHandler<Schema.Messages.RequestGetStickerSet, Schema.Messages.IStickerSet>
{
    protected override async Task<Schema.Messages.IStickerSet> HandleCoreAsync(
        IRequestInput input, Schema.Messages.RequestGetStickerSet obj)
    {
        // 1. Validate the input
        if (obj.Stickerset is not TInputStickerSetShortName { ShortName.Length: > 0 } shortName)
            RpcErrors.RpcErrors400.StickersetInvalid.ThrowRpcError();

        // 2. userId — from the token only
        var userId = input.UserId;

        // 3. Query the data
        var collection = database.GetCollection<BsonDocument>("eventflow-stickersetreadmodel");
        var doc = await collection
            .Find(Builders<BsonDocument>.Filter.Eq("ShortName", shortName.ShortName))
            .FirstOrDefaultAsync();

        if (doc == null)
            RpcErrors.RpcErrors400.StickersetInvalid.ThrowRpcError();

        // 4. Response — every TVector initialized
        return new TStickerSet
        {
            Set = new Schema.TStickerSet
            {
                Id = doc["StickerSetId"].AsInt64,
                AccessHash = doc["AccessHash"].AsInt64,
                Title = doc["Title"].AsString,
                ShortName = doc["ShortName"].AsString,
                Count = doc["Count"].AsInt32,
                Hash = 0
            },
            Packs = new TVector<IStickerPack>(),
            Documents = new TVector<IDocument>(),
            Keywords = new TVector<IStickerKeyword>()
        };
    }
}
```

**Checklist:** `internal sealed class` · namespace `...Handlers.LatestLayer.<Category>` ·
`input.UserId` · `RpcErrors` · every `TVector` initialized · XML doc with a link to the API.
Verify with: `/check-handler <path>`.

### What counts as "not implemented"

A handler is NOT implemented if it throws `NotImplementedException`, returns `null!`,
or returns an empty/default response without ever looking at the data:

```csharp
// ❌ not implemented
return Task.FromResult<ISavedMusic>(new TSavedMusic { Count = 0, Documents = [] });
```

It IS implemented if it validates the input, reads real data, uses the services,
performs the operation, and reports errors through `RpcErrors`.

---

## RPC flood control

Both Messenger hosts register `SessionAuthorizationPolicy`. `DefaultDataProcessor` checks
ownership before request tracking and context resolution, then charges one RPC after duplicate
suppression. Nested, deferred and LayerN dispatch revalidate ownership without charging again.
Redis keys `rpc-flood:{userId}:Global` and `rpc-flood:{userId}:<group>` share a cluster slot.
Only a successful admission consumes tokens. A refusal returns `420 FLOOD_WAIT_N` with the
longest time to the next token rounded up in seconds, without extending either deadline.
Clients may retry automatically. No server delay, Premium bypass or AppConfig flag.

`App__RpcFlood__<group>__Capacity` (1..1000000) and `PeriodSeconds` (1..86400)
control burst size and time to fully refill. Testgram defaults, not published Telegram quotas:
Global 120/10s for all active user RPCs including reads; Send 20/10s for messages.sendMessage,
sendMedia, sendMultiMedia and forwardMessages; Edit 10/10s for messages.editMessage; Search
10/30s for messages.search, messages.searchGlobal, contacts.search and channels.searchPosts.
Use the same settings and Redis database on both hosts. An album costs one RPC.

Login/bootstrap calls without active ownership checks, bots, transport and direct FileServer
routes are outside this budget. Existing auth, bot and feature quotas still apply.
Redis failure skips only this check; monitor `MyTelegram.RpcFlood` meter
`rpc.flood.redis_failures` and the rate-limited warning. For integration tests set
`TESTGRAM_TEST_REDIS` to a disposable Redis endpoint, never the deployment database.

## Common Patterns

### User validation
```csharp
var user = await userAppService.GetAsync(input.UserId);
if (user == null)
    RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();

var targetPeer = peerHelper.GetPeer(obj.Id, input.UserId);   // access hash check
```

### Service message + Updates
`SendMessageAsync` works **asynchronously** through event sourcing and does not return the
created message. The message will be created and delivered by push — but it cannot be returned
in the response, and fabricating a message object inside `Updates` is not allowed.

```csharp
var action = new TMessageActionSuggestBirthday { Birthday = obj.Birthday };
var sendInput = new SendMessageInput(
    input.ToRequestInfo() with { ReqMsgId = 0 },
    input.UserId,
    new Peer(PeerType.User, targetUserId),
    string.Empty,
    Random.Shared.NextInt64(),
    sendMessageType: SendMessageType.MessageService,
    messageType: MessageType.Text,
    messageAction: action);

await messageAppService.SendMessageAsync([sendInput]);

return new TUpdates
{
    Updates = new TVector<IUpdate>(),
    Users = new TVector<IUser>(),
    Chats = new TVector<IChat>(),
    Date = CurrentDate,     // Date is required
    Seq = 0
};
```
Examples: `SetHistoryTTLHandler`, `SuggestBirthdayHandler`; `SendMessageHandler` returns `null!`.

### Atomic ID counter
```csharp
var result = await database.GetCollection<BsonDocument>("counters").FindOneAndUpdateAsync(
    Builders<BsonDocument>.Filter.Eq("_id", "sticker_set_id"),
    Builders<BsonDocument>.Update.Inc("seq", 1),
    new FindOneAndUpdateOptions<BsonDocument>
    {
        IsUpsert = true,
        ReturnDocument = ReturnDocument.After
    });
var nextId = result["seq"].AsInt64;
```

### Batch instead of N+1
```csharp
// ❌ N+1
foreach (var id in ids)
    await col.Find(f => f["DocumentId"] == id).FirstOrDefaultAsync();

// ✅ a single query
var docs = await col.Find(Builders<BsonDocument>.Filter.In("DocumentId", ids)).ToListAsync();
var map = docs.ToDictionary(d => d["DocumentId"].AsInt64);
```

### Safe Bson reads
```csharp
private static long GetInt64(BsonValue v) => v.BsonType switch
{
    BsonType.Int64  => v.AsInt64,
    BsonType.Int32  => v.AsInt32,
    BsonType.Double => (long)v.AsDouble,
    _ => throw new InvalidCastException($"Cannot convert {v.BsonType} to Int64")
};

// FileReference may be Binary, Array, or absent
byte[] fileRef = doc.GetValue("FileReference", BsonNull.Value) switch
{
    { BsonType: BsonType.Binary } b => b.AsBsonBinaryData.Bytes,
    { BsonType: BsonType.Array } a  => a.AsBsonArray.Select(x => (byte)x.AsInt32).ToArray(),
    _ => []
};
```

### Config through IOptions (no hardcoded IPs/ports)
```csharp
public MyHandler(IOptions<MyTelegramMessengerServerOptions> options)
{
    var ip = options.Value.WebRtcConnections[0].Ip;
}
```

---

## TL Schema

| TL | C# | Notes |
|----|-----|---------|
| `int` / `long` | `int` / `long` | |
| `string` | `string` | UTF-8 |
| `bytes` | `byte[]` | |
| `Vector<T>` | `TVector<T>` | **never null** |
| `flags.N?T` | `T?` | optional field |
| `true` | `bool` | flag field |

```bash
/schema-jppgr-am search inputStickerSetItem     # find a constructor
/schema-jppgr-am diff 222 223                   # what changed between layers
/schema-jppgr-am layer 222                      # the full layer
/schema-jppgr-am hex2object <hex> 222           # decode a payload
```

**Dates and int overflow:** store timestamps in Mongo as `long`, cast in TL:
`ExpireDate = (int)doc["ExpireDate"].AsInt64`. Current time —
`(int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()`.

**Required fields:** on `TChannel`/`TUser` and friends, set `Photo = new TChatPhotoEmpty()`,
`RestrictionReason = new TVector<IRestrictionReason>()` — otherwise the client hits a
NullReferenceException.

---

### Layer 227 compatibility

The gateway uses the [final Layer 227 schema](https://telegra.ph/Layer-227-06-12-2) and forwards
requests in Layer 237. For guarded joins, 227 alone expects a nested `WebViewResult` in
`messages.chatInviteJoinResultWebView#2f51c337`. It cannot call `messages.requestChatJoinWebView`
with a query ID like 228+. `BotGuardService` reads the negotiated layer from the gateway's Redis
layer cache and uses the same launch builder and applicant checks for both paths. The gateway
recognizes the historical constructor and converts the nested users. See `Layer227Tests`.

Inline rich previews resolve attachments with the bot's access hashes. Selection is restricted to
the querying user and checks `rich_message_posting` again via `StoreAsync` before dispatching the
resolved body. The optional rich payload follows the inline ID in `SendWebViewMessageCommandEvent`.

### Layer 228 compatibility

Layer 228 clients are decoded by the schema-driven gateway and dispatched to the canonical Layer
237 handlers. Keep the final Layer 228 schema pinned by `Layer228Tests`: its chat-join webview result
contains `bot_id`, `query_id`, and `users`; `messages.searchGlobal` carries an optional community;
and `channels.getAdminedPublicChannels` carries `for_community_peer`. The preview-only
`ephemeral_receiver_bot_id` field is absent from the final schema, and the [release schema](https://schema.jppgr.am/api/layer?layer=228&format=json)
includes `ephemeral.editMessage#13f250ee`, `updateEphemeralBotCallbackQuery#9b380762` and
`auth.cancelWebTokenAuthorization#490dada1`. The gateway applies these corrections only to 228.

Community membership derives from active channel memberships. The creator manages links and bans;
linked chat owners submit requests. The `communities` collection stores versioned links, requests,
bans and per-user collapsed state. Its unique partial index on `Links.PeerId` also covers bots.
Older records are upgraded on first use. New community IDs are outside TDLib's regular channel range;
`updateChannel` must carry that community ID. The two AppConfig limits are independent.

Ephemeral messages use `ephemeral:message:{chat}:{id}` in Redis for 15 minutes, with the configured
message encryption when enabled. Compare-and-set edits retain the original TTL. Delivery, editing and
deletion only push to the two parties. No group history entry is created. Callback answers use
`pending_callback_queries`; submitted complaints go to `message_reports` with `ephemeral` and
`author_id`.

### Layer 229 (Android 12.10.4, build 7099)

The [stable schema](https://telegra.ph/Layer-229-Preview-08-20-5) omits the preview Firebase passkey
credential and includes `messages.setWebViewResult#e41cd11d`. The gateway maps its numeric query ID
to the bot webview checkout and maps a successful `webViewMessageSent` back to Bool. The canonical
layer stays at 237.

`ephemeral_welcome_messages_max` is an integer (default 3, 0 disables the feature). The creator or an
active administrator with `manage_welcome_messages` (bit 20) can manage templates. Use
`ephemeral.sendMessage` / `editMessage` with `welcome`, the chat peer and `inputUserEmpty`.
`ephemeral_welcome_messages` stores ordered TL bodies and a compare-and-swap hash per chat; pass
the last hash to `getWelcomeMessages` for NotModified. The membership event delivers individual
copies through Redis. Peerless edits/deletes require an unambiguous author, receiver and message ID.
Forwards with `from_ephemeral` use that temporary store, never a history lookup by the same ID.

Firebase PNV requires a Firebase project and an HTTPS adapter for the
[Android PNV credential exchange](https://firebase.google.com/docs/phone-number-verification/android/custom-flow).
Configure `App__FirebasePnv__ProviderUrl`, `App__FirebasePnv__ProjectNumber` and the bearer secret
`App__FirebasePnv__ProviderToken` on command-server. The adapter contract is POST `/intent` with
`{nonce}` returning `{digital_credential_payload}` (a JSON string), then POST `/exchange` with
`{nonce, google_token}` returning `{token}` (Firebase JWT). The server checks the signature against
Google's JWKS, project, expiry, nonce, phone and test-number flag. Each step consumes a five-minute
Redis state bound to the permanent key. Without configuration the RPC returns `FIREBASE_PNV_UNAVAILABLE`.
Verify that the deployed session-server admits all three anonymous auth RPCs before enabling the flow.

## MongoDB

| Collection | Purpose | Key fields |
|-----------|------------|-----------|
| `eventflow-stickersetreadmodel` | Sticker sets | StickerSetId, ShortName, Slug, DocumentIds |
| `eventflow-documentreadmodel` | Files | DocumentId, AccessHash, FileReference |
| `eventflow-channelreadmodel` | Channels | ChannelId, UserName, Title |
| `promo_data_config` | Global `help.getPromoData` settings | `_id` = `global`, Enabled, ExpiresSeconds, ChannelId or ChannelUsername, Proxy, PsaType, PsaMessage, PendingSuggestions, CustomPendingSuggestion |
| `promo_data_dismissals` / `dismissed_suggestions` | Per-user hidden PSA/MTProxy peer and suggestion IDs | UserId, PeerId, PsaType / Suggestion |
| `eventflow-userreadmodel` | Users | UserId, Phone, UserName, Usernames |
| `call_sessions` | Calls | CallId, AccessHash, Date (TTL 30 days) |
| `stories` | Stories | OwnerPeerId, StoryId, Date |
| `businesschatlinks` | Business chat links | UserId, Slug (unique), Title, Message, Entities (TL vector bytes), Views, CreatedAt |
| `eventflow-quickreplylistreadmodel` | Quick reply shortcuts, one row per user | OwnerUserId, Shortcuts [{ShortcutId, Name}] in user order |
| `connected_business_bots` | The account's connected business bot (one per user) | UserId, BotId, ConnectionId (unique), Recipients{…, Users, ExcludeUsers}, Rights, Date, Device, Location, Confirmed |
| `web_browser_settings` | Per-account browser settings; compare Revision on writes, hash the returned settings on reads | _id (user id), Revision, External, CloseButton, ExternalDomains, InAppDomains |
| `paused_business_bot_chats` | Chats where the business bot is paused | UserId, PeerId, PausedAt |
| `bot-qts-counters` | Shared qts sequence of bots | `_id` = bot user id, Value |
| `business_auto_replies` | Greeting/away claims, one per chat and kind | `_id` = `{BusinessUserId}:{PeerUserId}:{greeting|away}`, LastSentDate, PeriodKey |
| `star-gifts` | Star gifts | GiftId, Stars |
| `fragment_collectibles` | Fragment NFT | type, username/phone |
| `channel_admin_log` | Admin log (recent actions) | channel_id, event_id (per-channel counter), filters[], search_text, date (TTL 48 h) |
| `scheduled_messages` | Schedule queue | ScheduledMessageId, PeerId/PeerType, SenderUserId, ScheduleDate (`0x7FFFFFFE` = when online), RepeatPeriod, Item (full `MessageItem`), ClaimedUntil |
| `account_deletions` | Delayed account deletion (2FA) | `_id`/UserId, PhoneNumber, Hash (confirmphone link), DeleteAt, RequestedByPermAuthKeyId, PhoneCodeHash, ClaimedUntil |
| `user_status` | Last seen presence | UserId, LastOnline, Online |
| `passport_values` | Telegram Passport documents | `_id` = `{UserId}:{Type}`, Data/DataHash/DataSecret, *FileId(s), Hash |
| `passport_files` | Passport scans (descriptors) | Id, AccessHash, OwnerUserId, FileHash, Secret, Size, Parts |
| `passport_file_parts` | Passport scans (bodies) | `_id` = `{FileId}_{PartIndex}`, FileId, Offset, Bytes |
| `passport_errors` | Errors reported by a bot | UserId, BotId, Kind, Type, Hash/Hashes, Field, Text |
| `passport_phones` / `passport_emails` | Verified plain values | UserId, Phone / Email |
| `bot-verifier-settings` | Bots allowed to verify (seeded by hand) | BotId (unique), Icon, Company, CustomDescription, CanModifyCustomDescription |
| `bot-verifications` | Issued verification badges | BotId, Icon, Company, Description, UserId **or** ChannelId |
| `saved_gifs` | Saved GIFs (`messages.getSavedGifs`) | `_id` = `{UserId}:{DocumentId}`, UserId, DocumentId, Order (desc = newest first), Date |
| `gif_mp4_conversions` | `image/gif` → MPEG4 twins | `_id` = source DocumentId, Mp4DocumentId, Date |
| `tenor_gifs` | Tenor GIFs imported on send | `_id` = Tenor id, DocumentId, Date |
| `saved_ringtones` | Saved notification sounds (`account.getSavedRingtones`) | `_id` = `{UserId}:{DocumentId}`, UserId, DocumentId (what the list serves), OriginalDocumentId (0 unless converted), Order (desc = newest first), Date, DurationSeconds/Title/Performer (probed at upload; the file-server's document row has no audio attribute) |
| `ringtone_mp3_conversions` | non-MP3 sound → MP3 twin | `_id` = source DocumentId, Mp3DocumentId, Date |
| `web_file_cache` | Bodies proxied for `upload.getWebFile` | `_id` = SHA-256 of the URL, Url, MimeType, Bytes, CachedAt (TTL `App__WebFiles__CacheSeconds`) |
| `web_file_registrations` | URLs already registered with the file-server | `_id` = SHA-256 of the URL, Url, MimeType, FileId, Date |
| `emoji_groups` | Emoji/sticker/GIF search categories | For (`default`/`stickers`/`status`/`profile_photo`), Kind (`default`/`greeting`/`premium`), Title, IconEmojiId, Emoticons, Order |
| `emoji_keywords` | Localized emoji keyword lists (`messages.getEmojiKeywords`) | `_id` = `emoji-keyword-{lang}-{keyword}`, LangCode, Keyword, Emoticons, Version (one per language), Deleted |
| `default_emoji_lists` | Curated custom-emoji pickers (`account.getDefault*Emojis`) | `_id`/For (`profile_photo`/`group_photo`/`background`), DocumentIds (ordered) |
| `installed_sticker_sets` | Sticker sets a user installed | `_id` = `{UserId}:{StickerSetId}`, StickerSetType (`Regular`/`Mask`/`CustomEmoji`), Archived, Order (desc = top of panel), Date (`installed_date`) |
| `featured_sticker_sets` / `featured_emoji_sticker_sets` | Trending sets | StickerSetId, Order (asc), Archived (= dropped out of trending, served by `getOldFeaturedStickers`) |
| `read_featured_sticker_sets` | Trending badge, per user | `_id` = `{UserId}:{StickerSetType}`, ReadSetIds |
| `faved_stickers` / `recent_stickers` | Favourites and recents | UserId, DocumentId, Order (desc), Date; `recent_stickers` also Attached (mask list) |
| `attached_stickers` | Sets baked into a photo/video | `_id` = `photo:{id}` or `document:{id}`, StickerSetIds |
| `chatlist_invites` | Exported chat-folder links | `_id` = `chatlist-invite-{slug}`, Slug, CreatorUserId, FilterId, Title, PeerIds/PeerTypes, Revoked |
| `chatlist_hidden_updates` | Peers dismissed in a shared folder | `_id` = `{UserId}:{FilterId}`, HiddenPeerIds |
| `top_peers_settings` | `contacts.toggleTopPeers` opt-out | `_id` = UserId, Disabled |
| `top_peers_excluded` | Peers reset out of the rating | `_id` = `{UserId}-{Category\|all}-{PeerType}-{PeerId}`, UserId, Category (absent = every category), PeerType, PeerId |
| `top_peer_usage` | Recorded uses behind the categories no message expresses | UserId, Category, PeerType, PeerId, Date (unix), CreatedAt (TTL 90 days) |
| `wallpapers` | Wallpaper catalogue (what exists) | WallpaperId, AccessHash, Slug, DocumentId, MimeType, Listed (in every account's starting list), IsDefault (the wire flag), IsPattern, IsDark, Order (asc), Settings |
| `user_wallpapers` | The wallpaper list of one user (what they see) | `_id` = `{UserId}:{WallpaperId}`, Removed (tombstone for an unsaved preinstalled one), Order (desc = top), Settings |
| `chat_wallpapers` | Per-chat wallpaper (`messages.setChatWallPaper`) | UserId (owner; the channel itself for a channel), PeerId/PeerType, WallpaperId (0 = settings only), Overridden, Settings, PreviousWallpaperId/PreviousSettings (for `revert`) |
| `transcriptions` | Queued and finished voice transcriptions | `_id` = `MessageId.Create(ownerPeerId, msgId).Value`, OwnerPeerId/MsgId, PeerId/PeerType (echoed in the update), RequestedByUserId, DocumentId, TranscriptionId (never 0), Text, Pending, Failed, Attempts, ClaimedUntil (worker lease), TrialConsumed |
| `transcription_texts` | Recognised text, shared by document | `_id` = DocumentId, Text (may be empty), Language, Date |
| `transcribe_audio_trials` | Free-trial counter, per account | `_id` = UserId, Used, ResetDate (also the `FLOOD_WAIT_%d` deadline) |
| `transcription_ratings` | `messages.rateTranscribedAudio` feedback | `_id` = `{UserId}:{TranscriptionId}`, DocumentId, Good, Date |
| `translation_texts` | Translations already paid for (`messages.translateText`) | `_id` = SHA-256 of `{targetLang}\|{tone}\|{premium}\|{text}\|{entity fingerprint}`, Text, Entities (TL blob), Date (TTL `App__Translation__CacheDays`) |
| `peer_translations_disabled` | `messages.togglePeerTranslations` per account, per peer | `_id` = `{UserId}:{PeerType}:{PeerId}`, Disabled, Date |
| `factcheckers` | Independent fact-checkers allowed to edit/delete fact-checks | `_id` / UserId, Enabled, CanEditFactcheck, Country (2-letter ISO 3166-1 alpha-2) |
| `message_factchecks` | Fact-checks attached to broadcast channel posts | `_id` = `{OwnerPeerId}:{MessageId}`, OwnerPeerId, MessageId, Country, Text, TextData (TL `TextWithEntities`), Hash (non-zero), EditorUserId, Date |
| `eventflow-*` | Event sourcing | **do not modify directly** |

`help.getPromoData` reads the global document in `promo_data_config` (`_id: "global"`):

```javascript
db.promo_data_config.updateOne({ _id: "global" }, { $set: {
  Enabled: true, ChannelUsername: "official_news", ExpiresSeconds: 3600,
  Proxy: false, PsaType: "announcement", PsaMessage: "Welcome!",
  PendingSuggestions: ["SETUP_PASSWORD"],
  CustomPendingSuggestion: {
    Suggestion: "CUSTOM", Title: { Text: "Learn more" },
    Description: { Text: "Open details" }, Url: "https://example.org/help"
  }
} }, { upsert: true })
```

`Enabled` controls the sponsored channel, not suggestions; use `ChannelId` or `ChannelUsername`.
Set `Proxy: true` for an MTProxy sponsor (omits PSA text), or `PsaType` and `PsaMessage` for a PSA.
`ExpiresSeconds` defaults to 3600 and has a minimum of 60. `PendingSuggestions` is a string array.
Custom `Title` and `Description` may be strings or documents with `Text` and optional binary `EntitiesBytes` (serialized TL entities).
The response fills `peer` and `chats` from the resolved channel; `users` is empty for a channel.
Per-user `dismissed_suggestions` filters pending/custom suggestions; only inverted suggestions appear in the response's `dismissed_suggestions` field.
`help.hidePromoData` writes per-user exclusions to `promo_data_dismissals`.

```bash
docker compose -p mytelegram exec mongodb mongosh tg

db.getCollectionNames()
db["eventflow-stickersetreadmodel"].findOne({ ShortName: "mypack" })
db["eventflow-documentreadmodel"].find({ DocumentId: NumberLong("123") })
```

---

## Files and server-side video processing

File bodies live in the MinIO bucket `tg-files` under the plain file id (`{fileId}`, thumbnails as
`{fileId}_{sizeType}`). A body uploaded by a client is AES-256-CTR encrypted, and its key/iv sit in
`eventflow-filereadmodel`; a body created by the server (stickers, video renditions) is stored as-is
and has no entry there. Document metadata belongs to the **file-server** (external image, native
build, no source) and is created through its gRPC `MediaService` — `App__FileServerGrpcServiceUrl`.

```
gRPC SaveFile(id, accessHash, data, thumbSize)   # writes a body, max ~4 MB per call
gRPC CreateDocument(...)                          # registers the document read model
```

Because `SaveFile` caps at 4 MB, larger bodies (video renditions) are written straight to MinIO with
an AWS SigV4 PUT (`StoredFileStorage`, credentials from `Minio__AccessKey`/`Minio__SecretKey`), and
only the metadata goes through `CreateDocument`.

`messages.sendMedia` with a video addressed to a broadcast channel of at least
`App__VideoProcessing__MinChannelParticipants` members parks the message in the schedule queue with
`video_processing_pending`, converts it with **ffmpeg** (installed in the messenger-command-server
image) into `App__VideoProcessing__Heights` renditions, attaches them as
`messageMediaDocument.alt_documents` and only then sends it — see
https://corefork.telegram.org/api/scheduled-messages#automatic-video-processing .
Conversion runs in `VideoProcessingBackgroundService`; after 3 failed attempts the video is delivered
unconverted rather than lost.

---

## File references

Every `document` and `photo` carries a `file_reference` that a client caches, quotes back, and must be
able to refresh when it expires. It used to be sixteen random bytes minted once at creation and stored
in Mongo — never expiring, never validated, and empty on the wallpaper, ringtone, theme and story
paths. `Services/Services/FileReferenceHelper.cs` now mints and validates it.

* **20 bytes: `ts(4B big-endian unix) || HMAC-SHA256(secret, type||id||ts)[0..15]`.** The timestamp
  travels in the clear so validation is one HMAC rather than a walk over the whole lifetime; the value
  stays opaque, no client parses it. The secret is `App__FileReferences__SecretKey`, falling back to
  `App__AccessHashSecretKey` so an existing deployment needs no new variable.
* **The issue timestamp is quantised to half the lifetime**, and that is load-bearing twice over. A
  reference that changed per call would change the bytes of responses whose hash clients quote back —
  `emojies_sounds` carries one per document and `GetAppConfigHandler` folds it into the config hash, so
  `appConfigNotModified` could never fire again. And it puts a floor on validity: whenever a client
  fetches, at least half the lifetime is left, so an ordinary session never meets an expiry mid-download.
* **Not bound to the caller, and not bound to the source.** `AccessHashHelper2` already binds media to a
  session, and a per-session reference would break every path where a media object travels between
  accounts (a forward, an inline result, a bot reading a Passport scan). Telegram encodes the source,
  which is why its docs say to refetch from where the media last appeared; here that is left to the
  access hash. Clients cope either way — every one of them keys its repair machinery off the error
  prefix, not off the contents (tdlib `FileReferenceManager::is_file_reference_error`, Android
  `FileRefController.isFileRefError`, tdesktop `ApiWrap::refreshFileReference`).
* **One stamp on the way out, not forty by hand.** `IFileReferenceStamper`, called from
  `QueuedObjectMessageSender` next to `DcIdNormalizer`, walks the outgoing object graph through the
  generated `IAccessHashOwner` map and re-stamps every `TDocument`/`TPhoto`. Forty-odd places build a
  `TDocument`; a missed one is media no client can download *and* no client can repair, so completeness
  had to be structural. Individual builders mint too, which keeps the source honest — the same
  belt-and-braces the DcId normaliser uses.
* **A value inside a `jsonString` is out of the walk's reach.** `EmojiSoundAppConfigBuilder` puts the
  reference into `emojies_sounds.*.file_reference_base64` as text, so it mints its own; anything else
  that smuggles a reference through a non-`FileReference` field has to do the same.
* **Only four methods refuse a reference, because only four document the errors** (checked against
  corefork): `messages.sendMedia` (`FILE_REFERENCE_EMPTY`/`_EXPIRED`), `messages.sendMultiMedia` (the
  `FILE_REFERENCE_%d_*` forms), `channels.editPhoto` (`_INVALID`) and `upload.getFile` (all three).
  `saveGif`, `faveSticker`, the `stickers.*` editors, `editMessage`, `uploadMedia`, `photos.*`,
  `upload.getFileHashes` list none of them, and refusing there would break a client whose only fault is
  a cache older than the lifetime. **Before adding a check anywhere, read that method's "Possible
  errors" list.**
* **The spelling is the contract.** tdlib takes the digits straight after `FILE_REFERENCE_` as the index
  into the failing vector and then looks for a `COVER_` prefix; Android's `getFileRefErrorIndex` only
  parses an index out of a name that also ends in `_EXPIRED`, and its `isFileRefErrorCover` looks for
  `COVER_EXPIRED`. So `inputMediaDocument.video_cover` is refused as `FILE_REFERENCE_[%d_]COVER_*` —
  reporting it as the document's own reference makes the client repair the wrong file.
  `FILE_REFERENCE_%d_EMPTY` and the `COVER_` family are composed in the helper: the generated
  `RpcErrors` list does not carry them.
* **`upload.getFile` for a stored document never reaches this repository** — `FileDownloadLaneRouter`
  forwards everything but `inputGroupCallStream` to the closed file-server, which ignores the field. So
  the router validates the reference itself and diverts **only the failures** into the messenger lane,
  where `GetFileHandler` answers the error before its `FILE_ID_INVALID` fallback. Valid requests go
  straight through as before; a parse failure forwards as before, because the router sits on the path of
  all downloading.
* **`App__FileReferences__Mode` is `Off` / `LogOnly` / `Enforce`, and `LogOnly` is not optional on first
  deploy.** It computes the check and logs `file_reference would have been refused` without failing the
  request. An emit path still handing out a stale or empty reference shows up there as a log line
  instead of as dead media. An unset or misspelled mode means `LogOnly`, never `Off` and never `Enforce`.

```bash
# 1. deploy with Mode=LogOnly, watch for a full day
docker compose -p mytelegram logs --since 24h messenger-command-server messenger-query-server \
  | grep "file_reference would have been refused"
# 2. only then App__FileReferences__Mode=Enforce
```

The stored `FileReference` fields left in `eventflow-documentreadmodel` and `eventflow-photoreadmodel`
are dead: nothing reads them, and new writes do not create them. They are harmless and deliberately not
migrated away — one `$unset` sweep would be all it takes, but it buys nothing a deployment can feel.

Probing it needs a throwaway Telethon script (temp dir, not `scripts/`); copy the connection and RSA
registration block out of `scripts/verify_stickers.py`. Worth asserting: a download with a fresh
reference; one flipped byte answering `FileReferenceInvalidError`; an empty one answering
`FileReferenceEmptyError`; a three-item `sendMultiMedia` whose second entry is broken answering exactly
`FILE_REFERENCE_1_INVALID` (Telethon humanizes the class, so match on `error.message`); and every
refresh source — `getStickerSet`, `getSavedGifs`, `getWallPapers`, `getSavedRingtones`,
`getStoriesByID`, `getPremiumPromo`, `getMessages` — returning a **non-empty** reference. A source that
returns an empty or stale one is dead media the moment `Enforce` goes on.

### messages.getDocumentByHash

Answers "do you already have these bytes?" so a client can send a file by id instead of uploading it
again. It threw `NotImplementedException`, which clients read as a hard error rather than as "not here".

* All three arguments match: `sha256`, `size` and `mime_type`. The hash alone would return a document of
  a different length or type for the same bytes.
* A digest that is not 32 bytes is `SHA256_HASH_INVALID`; an unknown body is **`documentEmpty`**, which
  is what lets the client fall back to uploading. (The `documentEmpty` answer is inferred from the
  method's error list — it documents no "not found" error — and is not measured against prod.)
* `Sha256` on `eventflow-documentreadmodel` is recorded at creation time, and only where this repo holds
  the bytes: `GifDocumentPublisher` and the video renditions. **Documents stored before this — every
  sticker, custom emoji, ringtone, theme, and anything the file-server created — carry no hash and are
  never matched**, so a client asking about them is told `documentEmpty` and uploads the file again.
  That is the correct fallback, just not the optimal one; filling them in would mean streaming every body
  back out of the `tg-files` bucket and hashing it, which is a one-off sweep nobody has asked for. A hash
  must never be invented for a body the server cannot read — a client would then send a file this server
  has no way to serve.
* There is **no index** on `(Sha256, Size, MimeType)`. The lookup is a scan, which is affordable because
  clients call this once per file they are about to upload, and `MongoDbIndexesCreator` only covers read
  models EventFlow projects — this one it does not. Add one there if the method ever gets hot.

See https://corefork.telegram.org/api/file-references and
https://corefork.telegram.org/method/messages.getDocumentByHash

---

## GIFs

A GIF on Telegram is an **MPEG4 without sound** — `video/mp4` plus `documentAttributeAnimated`. Both
halves matter: tdlib refuses to save anything else ("Only MPEG4 animations can be saved") and tdesktop
drops non-`isGifv()` documents out of the list it receives. Everything lives in `Services/Gifs/`.

* **Order is the contract.** Clients adopt the server's vector verbatim and hash it *in order*, so the
  list must be newest-saved-first and a re-save must move the entry to the front. `SavedGifStore` does
  that with a per-user counter (`counters/saved_gifs_order_{userId}`) and sorts `Order` descending.
* **The hash is unsigned.** `SavedGifHashHelper` implements
  [hash generation](https://corefork.telegram.org/api/offsets#hash-generation) over `document.id` with a
  `ulong` accumulator. `MessageSearchMongoHelper.CalcHash` shifts a signed `long` and therefore
  disagrees with every client once the accumulator goes negative — do not reuse it here.
  Android hashes only the first 200 ids, so `getSavedGifs` accepts that prefix variant too.
* **The server evicts**, not the client: past `saved_gifs_limit_default` (200) /
  `saved_gifs_limit_premium` (400) the oldest entry is deleted. Returning more than the limit breaks the
  hash, because clients truncate before hashing.
* **Sending a GIF saves it.** `SentGifProcessor`, hooked into `sendMedia` and `sendMultiMedia`, converts
  and then adds it — clients add to their *local* list on send without calling `saveGif`, so without this
  the entry vanishes on the next refetch.
* **`image/gif` is converted on send** by `GifTranscodeService` (ffmpeg `-an`, h264, yuv420p) and
  published by `GifDocumentPublisher`. The mapping is kept in `gif_mp4_conversions` so `saveGif` on the
  original id still works.
* **A server-made GIF document is written by hand**, because neither upload route produces one. gRPC
  `SaveMedia` with `inputMediaUploadedDocument` merges the parts of an upload the *file-server itself*
  received through `upload.saveFilePart` (it keeps them in its own upload directory), so parts staged in
  Mongo are invisible to it and it answers `messageMediaEmpty`. The gRPC `CreateDocument` shortcut
  hardcodes sticker attributes — a document created through it comes back with
  `documentAttributeImageSize(512, 512)` and `documentAttributeSticker`, never
  `documentAttributeAnimated`, which every client's saved-GIF list requires. Both were measured against
  the running file-server. So `GifDocumentPublisher` stores the body with `IStoredFileStorage` (plain
  SigV4 PUT under the file id, as the video renditions do) and writes the `eventflow-documentreadmodel`
  row itself, with `documentAttributeAnimated` + `documentAttributeVideo(nosound)` + the filename. Same
  sanctioned exception as the web file row below: `DocumentAggregate` in this repo is a stub and the real
  one lives in the closed file-server.
* **`@gif` is a real system bot** (`MyTelegramConsts.GifSearchBotUserId`), seeded by `UserDataSeeder`
  with `InlineEnabled` in `botfather-bot-state`, and answered **in-process** by `GifSearchBotService`
  (`getInlineBotResults` short-circuits on its id, like `SendMessageHandler` does for BotFather — the bot
  has no MTProto session). Results are this server's own GIFs plus Tenor
  (`App__Gifs__Tenor__*`); Tenor hits are `webDocumentNoProxy` URLs and are only imported as documents
  when the user picks one (`TenorGifImporter`, cached in `tenor_gifs`).
* **The grid tile plays `thumb`, not `content`.** Android swaps to the thumb for a `gif` result exactly
  when its mime type is `video/mp4` (`ContextLinkCell`), and tdlib treats such a thumbnail as an
  animation, so the preview is Tenor's `nanomp4` (~25 KB) with the full `mp4` only referenced. Tenor's
  animated `tinygif` is *not* requested at all: at 0.3–1.4 MB per result it is larger than the MPEG4 it
  previews, and thirty of them is what made GIF search look broken. Tenor answers are cached in Redis for
  `App__Gifs__CacheTimeSeconds`, because clients re-query on every keystroke.
* **Inline web media must be a *proxied* `webDocument`.** Android tests `instanceof TL_webDocument` and
  `TL_webDocumentNoProxy` is a sibling class, not a subclass, so a no-proxy result draws an empty tile
  forever — a GIF search answered with `webDocumentNoProxy` renders nothing at all. `InlineResultConverter`
  therefore emits `webDocument` with an access hash that is an HMAC of the URL (`WebDocumentUrlSigner`).
* **`upload.getWebFile` is answered by the file-server, not by this repo.** Its handler derives a file id
  from the URL, looks it up with `GetWebFileByFileIdQuery` and answers `WEBDOCUMENT_INVALID` when there is
  no row. Its own gRPC `SaveWebFile` (added to `mediaservice.proto`; field numbers were read out of the
  binary) does download and store the body, but creating the row fails inside that image — *"Reflection-based
  serialization has been disabled for this application"* in `WebFileDownloader.DownloadAsync`, because it is
  a native-AOT build whose `WebFile` aggregate lost the reflection EventFlow needs. So `WebFileRegistrar`
  does the half the binary cannot: gRPC `SaveWebFile` for the body, then it writes the
  `eventflow-webfilereadmodel` row itself. That is the one sanctioned exception to "never write
  `eventflow-*` directly" — the owning aggregate is closed source and its write path is broken, so a
  proxied `webDocument` is otherwise unreadable. A URL that fails to register goes out as
  `webDocumentNoProxy` instead, and only registered URLs are proxied (`IWebDocumentProxy.CanProxy`).
  For an **image** the file-server fails one step earlier: `DownloadPhotoAsync` stores the body AES-CTR
  encrypted, then dies serializing `WebFileCreatedEvent` (missing AOT metadata), so no
  `eventflow-filereadmodel` key is written and `upload.getWebFile` serves the ciphertext. The registrar
  then re-uploads the plain body to MinIO with `IStoredFileStorage` as `{fileId}_webfile` — the object
  `getWebFile` actually reads (a keyless body is served as is);
  videos are unaffected and keep their key.
  The messenger keeps its own `GetWebFileHandler` for a deployment without that file-server.

See https://corefork.telegram.org/api/gifs

---

## Notification sounds (ringtones)

Three methods and one setting, all in `Services/Ringtones/`: `account.uploadRingtone` /
`saveRingtone` / `getSavedRingtones` keep the list (`saved_ringtones`), and
`account.updateNotifySettings` is what actually assigns a sound to a chat.

* **The upload is also the save.** Neither Android (`RingtoneUploader` →
  `RingtoneDataStore.onRingtoneUploaded`), nor tdesktop (`Api::Ringtones::ready`, which inserts the
  document into its own `_list.documents`), nor iOS (`_internal_uploadRingtone`, `[item] + sounds`) calls
  `saveRingtone` after `uploadRingtone` — all three assume the server already keeps it, and Android
  overwrites its cache with the server's list on the next refresh, so a sound the server did not save
  silently disappears. **Measured against real Telegram**: after `uploadRingtone` and with no
  `saveRingtone` at all, the sound is already in `getSavedRingtones` and it is first. tdlib *does* call
  `saveRingtone` right after uploading, which is why that method has to be idempotent and must not reorder
  an entry it already holds (prod answers `account.savedRingtone` to that call).
* **The hash is the server's to define, unlike the saved-GIF one.** Every client stores the value from
  the response and quotes it back unchanged (Android in preferences, tdesktop `_list.hash`, iOS in the
  cached list, tdlib in its log event); none computes one. So it only has to survive a restart and never
  be zero for a non-empty list — `SavedRingtoneHashHelper` over `VectorHashHelper.ComputeNonZeroHash`.
  It used to echo `obj.Hash` back, so `savedRingtonesNotModified` could never fire and the list was
  re-sent on every poll, which looks identical to healthy in the log.
* **`documentAttributeAudio` needs a real duration, and the only way to get one is to probe the body.**
  `IRingtoneAudioProbe` reads it with ffprobe; `IVideoTranscoder.ProbeAsync` cannot be used because it
  selects the first *video* stream and returns null without a width and height. The staged parts in
  `file_parts` are tried first (`UploadedFileReader`) so the attribute can travel to the file server with
  the upload, but **on this deployment they are never there** — `upload.saveFilePart` is served by the
  file-server, which keeps its own copy — so in practice the duration is read back from the object store
  *after* `SaveMedia` (`IStoredFileStorage.DownloadToFileAsync`, which decrypts a client upload) and kept in
  `saved_ringtones`. It is merged into the TL document on the way out by `RingtoneAudioAttribute`: the
  document row belongs to the file-server's aggregate, and a field written into it by hand would be undone
  by that aggregate's next event. With no ffprobe the response carries **no** audio attribute and
  `ringtone_duration_max` is not enforced — deliberate, a made-up duration is worse.
* **The duration is rounded to the nearest second, not up.** An MP3 encoder pads the stream, so a 3.0 s
  source probes as 3.02 s; `Math.Ceiling` reported 4 and would have refused a genuine five-second tone as
  six, because the client compares the number the server sent against the limit the server advertised.
  Real Telegram reports `duration = 3` for that same file, and its uploaded tone carries exactly two
  attributes — `documentAttributeAudio(duration, voice = false, title = null, performer = null,
  waveform = null)` and `documentAttributeFilename` — with `dc_id = 2`, a 21-byte `file_reference` and no
  thumbnails (measured). Whether it copies ID3 tags into `title`/`performer` when the file has any is
  untested; this server fills them from ffprobe when present, which no client is harmed by.
* **`RINGTONE_DURATION_TOO_LONG` and `RINGTONE_SIZE_TOO_BIG` are undocumented but mandatory.** The
  method's error table lists only `RINGTONE_MIME_INVALID`, yet Android matches both strings literally
  (`RingtoneUploader.error()`) and formats its own message with the limit from appConfig. They live in
  `RingtoneExtraRpcErrors`, and the numbers come from the same appConfig fields the client was told
  (`IRingtoneLimits`) — refusing at a different size than the advertised one produces a message that
  contradicts itself.
* **The document goes through `IMediaHelper.SaveMediaAsync`**, the same gRPC route `sendMedia` and
  `account.uploadWallPaper` take. Writing the `eventflow-documentreadmodel` row by hand, as this used to,
  leaves the uploaded body where no `upload.getFile` can reach it: the sound existed as metadata and
  played for nobody, with a `Size` of `parts × 512 KB` and a hardcoded 5-second duration.
* **MP3 or converted, and the converted document is a different one.** "If the notification sound is
  already in MP3 format, `account.savedRingtone` will be returned. Otherwise, it will be automatically
  converted and a `account.savedRingtoneConverted` will be returned, containing a new document object
  that should be used to refer to the ringtone from now on." `RingtoneConverter` does that with ffmpeg
  (`-vn -c:a libmp3lame`), publishes the twin the way `GifDocumentPublisher` publishes a server-made GIF
  (same sanctioned exception: the owning aggregate is in the closed file server), and records the pair in
  `ringtone_mp3_conversions` so a second save resolves to the same twin and an unsave quoting the
  original still finds the row. **The twin replaces the original in the list** — the upload already saved
  it, so keeping both would show one sound twice, once as the OGG nothing should refer to any more. With no
  ffmpeg the original is saved and `savedRingtone` returned — worse than MP3 (iOS is picky about
  notification formats) but not a dead entry.
* **The conversion needs the MinIO credentials on whichever server runs it.** `query-server` had none, so
  publishing the twin failed with `403 InvalidAccessKeyId` and every sound was silently saved unconverted;
  `Minio__Endpoint`/`AccessKey`/`SecretKey`/`BucketName` are now on both messenger services in
  `docker-compose.yml`.
* **`saveRingtone` validates the access hash, not the `file_reference`.** The method documents no
  `FILE_REFERENCE_*` error and Android and iOS both quote one out of their caches, so refusing a stale
  one would break saving a sound whose only fault is an old cache. It used to validate neither, and
  accepted any document at all — a sticker or a video became a "ringtone".
* **`peerNotifySettings` reports one sound per platform, `inputPeerNotifySettings` carries one.** The
  server does the split, from the session's `DeviceType`: Android reads `android_sound`, and TelegramCore
  takes `ios_sound` under `#if os(iOS)` and `other_sound` otherwise — so Telegram for macOS belongs with
  the desktop clients. An unknown platform fills all three rather than losing the choice.
  `NotificationSoundConverter` owns both directions and the split.
* **Merge partial edits, but distinguish inherited mute from explicit unmute.** A sound-only change
  must preserve the mute and a mute-only change must preserve the sound. For a dialog or forum topic,
  Android's `NotificationsController.setDialogNotificationsSettings` removes `notify2_` on unmute
  when the category is enabled. `updateServerNotificationsSettings` then sends previews, silent posting
  and sound without `mute_until`. Clear the stored mute override in that case and for empty settings:
  the missing TL bit lets the client inherit from the parent. An explicit `mute_until = 0` must keep
  bit 2 set so the chat can remain enabled even when its category is muted.
* **A `notificationSoundRingtone` id is stored without checking the saved list.** Android sends the sound
  in the same call as `mute_until`, so answering `SETTINGS_INVALID` for a list that went stale on another
  device would also lose the mute; tdlib does not validate either, and a client whose id no longer
  resolves falls back to its own default.
* **The three category forms are part of this surface.** `inputNotifyUsers` / `inputNotifyChats` /
  `inputNotifyBroadcasts` are stored under their peer type with no peer id, exactly how
  `account.getNotifySettings` reads them back — that is where Android's "Notifications and Sounds" screen
  sets a tone for all private chats, groups or channels at once. `inputNotifyForumTopic` uses
  `peer_topic_notify_settings` keyed by user, peer and topic, independently of the channel's settings.
* **`updateSavedRingtones` and `updateNotifySettings` are both pushed**, excluding `PermAuthKeyId` (with
  PFS the request arrives on a temporary key). Neither existed: a sound added on one device never
  appeared on another, and Android reads notify settings once and then waits for that update forever.
* **`account.getNotifySettings` has to resolve the peer exactly like the write path.** It had its own
  switch reading `inputPeerSelf` as `PeerType.User` while `IInputPeer.ToPeer` normalises any peer whose id
  is your own to `PeerType.Self` (which is also what the Saved Messages dialog id is built from) — two
  different aggregate ids, so a sound or a mute set for Saved Messages was stored and never read back. Both
  handlers now call `IPeerHelper.GetPeer`.
* **ffmpeg is now installed in both messenger images.** Which of the two queues serves
  `account.uploadRingtone` is decided by the closed session-server, so `query-server`'s Dockerfile
  carries the same conditional install block as `command-server`'s. It costs ~580 MB of image
  (355 MB → 933 MB).

Probing it needs a throwaway Telethon script (temp dir, not `scripts/`); copy the connection and RSA
registration block out of `scripts/verify_stickers.py`. All of the following was measured once against this
deployment: `uploadRingtone` of a real MP3 comes back with a non-empty `file_reference`, the real `size`, a
`documentAttributeAudio` whose duration matches the file, and a working `upload.getFile`; the sound is in
`getSavedRingtones` **without** any `saveRingtone` call; re-quoting the returned hash answers
`savedRingtonesNotModified`, and both the hash and the order are stable across calls; re-saving neither
duplicates nor reorders; an OGG through `saveRingtone` answers `savedRingtoneConverted` with a **different**
id that downloads as `audio/mpeg` and **replaces** the original in the list, and `unsave` through the
original id removes it; a body over `ringtone_size_max` answers `RINGTONE_SIZE_TOO_BIG`, one longer than
`ringtone_duration_max` `RINGTONE_DURATION_TOO_LONG`, a `video/mp4` mime `RINGTONE_MIME_INVALID` and a wrong
access hash an error rather than a save; and `updateNotifySettings` with `notificationSoundRingtone` comes back from `getNotifySettings` **and**
`getDialogs`, in the field for the session's platform, and survives a later mute-only call; and a **second
session** of the same account receives `updateSavedRingtones` (on the upload and on the unsave) and
`updateNotifySettings`, while the writing session is excluded from both. Telethon humanizes error strings,
so match on `error.message`.

See https://corefork.telegram.org/api/ringtones

---

## Voice message transcription

Two methods, one background worker and one external service: `messages.transcribeAudio` queues the work
and answers `pending`, `TranscriptionBackgroundService` recognises it and pushes
`updateTranscribedAudio`, `messages.rateTranscribedAudio` records the verdict. Recognition is
**Deepgram** (`nova-3`) by default. Everything lives in `Services/Transcription/`; per-message state is
`transcriptions`, the text cache `transcription_texts`, the free quota `transcribe_audio_trials`.

* **The answer has to be `pending`, and that is a hard constraint rather than a design preference.**
  tdlib caps this one request at **eight seconds** (`TranscribeAudioQuery::send` sets
  `total_timeout_limit_ = 8`), which no download plus ffmpeg plus recognition round trip fits into. The
  other end of the same constraint: tdlib fails a pending transcription after **60 seconds**
  (`AUDIO_TRANSCRIPTION_TIMEOUT`), so the worker polls every second, leases for 120 s and backs off in
  5 s steps rather than the minutes `VideoProcessingBackgroundService` can afford.
* **`transcription_id` is the only thing that matches an update to a request, and it must never be 0.**
  tdlib looks the id up in `pending_audio_transcriptions_` and returns silently when it is unknown —
  *"flags_, peer_ and msg_id_ must not be used"* is a comment in its own source — while a zero id is
  rejected outright (`"Receive no transcription identifier"`) and asserts fatally if it arrives in an
  update. The stub this replaced answered `transcription_id = 0` with the text
  `"TranscribeAudioHandler not implemented"`, which is both of those failures at once.
* **An exhausted trial is `FLOOD_WAIT_%d`, not `PREMIUM_ACCOUNT_REQUIRED`.** Every client turns that
  error into the cooldown it displays: Android's `TranscribeButton` sets the remaining count to 0 and
  `cooldownUntil = now + X`, tdlib does the same through `Global::get_retry_after`, iOS maps it to
  `limitExceeded`. Non-Premium Android even sends `RequestFlagDoNotWaitFloodWait` so the error reaches
  the UI instead of being retried. `PREMIUM_ACCOUNT_REQUIRED` is only for a deployment that set
  `transcribe_audio_trial_weekly_number` to 0, where there is no cooldown to report.
* **`transcribe_audio_trial_weekly_number` is 3, not 0.** At 0 tdesktop hides the trial UI entirely
  (`Transcribes::trialsSupport()` needs `weekly_number > 0 || cooldown_until > 0`) and no non-Premium
  user is ever offered the button. Changing the table means bumping `AppConfigHelper._hash` in the same
  commit — it is a constant, and clients sit on `appConfigNotModified` forever otherwise.
* **`trial_remains_num` and `trial_remains_until_date` share flag bit 1**, so they travel together or
  not at all: setting one dereferences the other while the response is being serialized, which is past
  the point a handler can fail cleanly (the same trap `wallPaperSettings` fell into). iOS also reads the
  date as the cooldown *exactly* when the count is 0 and **clears** its stored cooldown when the date is
  missing, so the call that empties the quota must carry both.
* **A try is spent at request time and refunded when recognition fails.** Request time is when the
  number reaches the client — the response that starts the work carries it, and Android and tdesktop
  render it at once. But nobody should lose one of three weekly tries to a provider outage, so a final
  failure hands it back (logged).
* **A repeat call is free and answers the same id.** Clients cache a finished transcription and never
  re-ask (tdlib returns early on `is_transcribed_`, Android checks `voiceTranscriptionFinal`), so a
  second call means a cleared cache or another device. The text cache is keyed by **document**, not by
  message, so the same voice note forwarded into ten chats is recognised once. A *failed* row is the one
  thing that is not an answer: tapping the button again is the only retry a user has, so `EnqueueAsync`
  replaces it.
* **Round video notes count.** tdlib's `can_recognize_message_speech` accepts exactly `VoiceNote` and
  `VideoNote`, Android offers the button for `isVoice() || isRoundVideo()`, tdesktop marks the entry
  `roundview` for `document->isVideoMessage()`. Ordinary music does **not**: it carries a
  `documentAttributeAudio` too and only the `voice` flag separates the two, so accepting any audio
  attachment spends a trial try on a track no client will draw the result for.
* **A failure is pushed as an empty final update, not as silence.** The wire has no way to say
  "recognition failed" — `updateTranscribedAudio` carries only `pending` and `text`. Left silent, tdlib
  waits its full 60 s and **Android waits forever**: nothing in `TranscribeButton` times an operation
  out, so the spinner stays until the app restarts. An empty final update is also exactly what Android
  writes for itself when the RPC fails (`text = ""`, `isFinal = true`).
* **The update is pushed to *all* the caller's sessions, including the calling one** — the opposite of
  `updateSavedRingtones` and the other notifiers. The caller holds a *pending* result and the update is
  the only thing that completes it. It carries no `pts` and tdlib handles it outside the pts machinery.
* **A supergroup boosted to `group_transcribe_level_min` (6) transcribes free for its non-Premium
  members**, which is what tdesktop's `Transcribes::freeFor()` compares against and the only reason that
  appConfig field exists.
* **`transcribe_audio_trial_cooldown_until` is per account**, so it cannot live in the shared
  `AppConfigHelper.g.cs`; `GetAppConfigHandler` appends it per caller and folds it into the hash, the
  same arrangement `emojies_sounds` uses. It is emitted **only** while a cooldown is pending — every
  client defaults the key to 0 when absent, and a value that moved with every quota change would break
  `appConfigNotModified` for everybody.
* **OGG needs no transcode on Deepgram, and does on everything else.** A Telegram voice note is OGG
  OPUS and a round video note is MP4. Measured against the live Deepgram API: both are transcribed **as
  they are** in under a second — it sniffs the container and pulls the audio out of the MP4 itself — so
  `TranscriptionAudioPreparer` only downloads the body and ffmpeg is not on this path at all. The
  OpenAI-compatible shape is the opposite: VoidAI refuses OGG with *"unsupported audio format. Supported:
  mp3, mp4, mpeg, mpga, m4a, wav, webm, flac"* although its docs list `ogg`, so there the body is
  converted with `ffmpeg -vn -ac 1 -ar 16000 -c:a libmp3lame` first (which also drops a round message's
  video track). `ISpeechRecognitionClient.AcceptsAsIs` is the switch, and it only says yes for containers
  Deepgram was actually seen to take — a body it cannot parse comes back as a **non-retryable** 400
  `failed to process audio: corrupt or unsupported data`.
* **Two wire shapes, one setting.** `App__Transcription__Provider=Deepgram` (default) is
  `POST {BaseUrl}/listen` with `Authorization: Token …`, the audio as the **raw request body** and the
  options as query parameters; `OpenAiCompatible` is `POST {BaseUrl}/audio/transcriptions` with
  `Authorization: Bearer …` and `multipart/form-data`. Nothing else in the surface knows the difference.
* **`nova-3` + `detect_language=true` is the default because a messenger has no one language.** nova-3
  covers 142 languages including Russian (`GET /v1/models`), and the detected value comes back as
  `results.channels[0].detected_language` — verified end to end by round-tripping German TTS through OGG
  OPUS and getting `de` with a perfect transcript. `smart_format=true` is what makes the text punctuated
  and capitalised; without it the transcript is one lower-case run, which is what a client would draw.
  The language is only recorded in `transcription_texts`, never sent to a client — the API has no field
  for it.
* **Deepgram reports errors as `{"err_code","err_msg","request_id"}`** with 401 `INVALID_AUTH`, 403
  `INSUFFICIENT_PERMISSIONS` (the project cannot use that model) or 400 for an unparseable body — none of
  them retryable. Only 429 and 5xx are retried, on either provider.
* **The multipart field names are quoted explicitly** on the OpenAI path.
  `MultipartFormDataContent` writes `name=file; filename=voice.mp3` when the values need no escaping,
  while curl, the OpenAI SDKs and RFC 7578 all use the quoted form — a gateway that only accepts the
  common spelling would answer "no file provided" for a request that looks perfectly well formed from
  here.
* **`response_format` follows the model** on the OpenAI path: `verbose_json` (which is what carries the
  detected language) for the whisper family, plain `json` for the `gpt-4o-*-transcribe` models, which
  answer 400 for it.
* **An empty transcript is a success**, and it is cached. A voice note that is three seconds of silence
  has been recognised; asking again would cost the same and answer the same.
* **The recognition provider is configuration, not code** — `App__Transcription__{Provider,BaseUrl,ApiKey,Model}`.
  The key belongs in `docker/compose/.env`, which is gitignored; `.env.example` carries only the
  placeholder. Both messenger services need the settings, because which one serves the RPC is decided by
  the closed session-server; the worker itself runs only in command-server.

```bash
# is the provider reachable at all? a non-200 here is not a code problem
curl -s -o /dev/null -w '%{http_code}\n' -X POST \
  "https://api.deepgram.com/v1/listen?model=nova-3&smart_format=true&detect_language=true" \
  -H "Authorization: Token $KEY" -H "Content-Type: audio/ogg" --data-binary @voice.ogg

docker compose -p mytelegram logs messenger-command-server | grep -i transcri
docker compose -p mytelegram exec -T mongodb mongosh tg --quiet --eval \
  'printjson(db.transcriptions.find().sort({Date:-1}).limit(3).toArray())'
```

Probing it needs a throwaway Telethon script (temp dir, not `scripts/`) with two logins of the same
account, copying the connection and RSA registration block out of `scripts/verify_stickers.py`. Worth
asserting: `transcribeAudio` answers in well under a second with `pending = True` and a non-zero
`transcription_id`; the second session receives `updateTranscribedAudio` with **that** id,
`pending = False` and the text, inside 60 s; a repeat call returns the same id and the finished text with
`trial_remains_num` unchanged; a round video note transcribes; a music document and a text message both
answer `MsgVoiceMissingError`; an unknown `msg_id` answers `MsgIdInvalidError`; on a non-Premium account
calls 1..3 carry `trial_remains_num` 2/1/0 **with** `trial_remains_until_date` on all three and call 4
answers `FLOOD_WAIT_%d`; a note longer than `transcribe_audio_trial_duration_max` answers
`MSG_VOICE_TOO_LONG`; `rateTranscribedAudio` lands in `transcription_ratings`; and `help.getAppConfig`
re-quoted with its own hash answers `appConfigNotModified` until the quota runs out, after which it
carries `transcribe_audio_trial_cooldown_until`.

See https://corefork.telegram.org/api/transcribe

---

## Message translation

Three methods and two appConfig keys: `messages.translateText` translates, and
`messages.togglePeerTranslations` / `channels.toggleAutotranslation` are the two settings around it.
Translation itself is **DeepL** (`App__Translation__*`); everything else lives in
`Services/Translation/`, the per-peer setting in `peer_translations_disabled`, the paid-for text in
`translation_texts`.

* **All three were broken, in three different ways.** `translateText` answered every request with the
  literal string *"The external translation API is not configured for MyTelegram…"* — a fabricated
  translation, which to every client is a successful one — and ignored the `text` form entirely, so an
  instant-view article got an **empty** vector. `togglePeerTranslations` answered `boolTrue` and stored
  nothing. `toggleAutotranslation` wrote `TranslationsDisabled` straight into
  `eventflow-channelreadmodel`: the wrong field (that one is the *per-user* popup flag), on a read model
  that has no such property, bypassing `ChannelAggregate`, with no `updateChannel` pushed.
* **The answer is positional and the count must match exactly.** Clients pair the returned vector with
  their request list by index — tdlib refuses a mismatch outright (`"Receive invalid number of results"`),
  Android hands `translated.get(i)` to the callback registered for `ids.get(i)`. So there is one entry per
  input in input order, a message with no caption contributes an **empty** entry rather than being
  skipped, and a provider that answers a short vector is a failure rather than a partial result.
* **`translations_manual_enabled` and `translations_auto_enabled` are not optional, and absent is not a
  neutral default.** iOS (`AccountContext.swift`), Unigram (`ClientService.cs`) and tweb
  (`usePeerTranslation.ts`) all read a missing key as `"disabled"` and then draw **no translation UI at
  all**; only Android and TelegramSwift default it to `"enabled"`. Both are `jsonString` —
  `enabled | alternative | system | disabled` — and prod serves `"enabled"` for both (measured against a
  captured `help.getAppConfig`). Adding them means bumping `AppConfigHelper._hash` in the same commit.
* **Entities are for Premium only, and they are carried as HTML.** Each entity becomes a
  `<span id="N">` and the batch goes out with `tag_handling=html`, which makes DeepL *reposition* the
  tags around the translated words. Verified end to end through this repo's own code:
  `Hello <span id="0">dear friend</span>, see <span id="1">here</span> and ask <span id="2"
  translate="no">@durov</span> about <span id="3" translate="no">print(1)</span>` came back with bold on
  `уважаемый друг`, the link label on `с этой информацией`, its `url` intact, and `@durov`/`print(1)`
  untranslated. Content that is not language — code, pre, the autogenerated entities, a custom emoji, a
  person's name — carries `translate="no"`, which DeepL honours; a link *label* does not, because the
  address travels in the entity rather than in the markup.
* **Offsets are UTF-16 code units.** An emoji outside the BMP is two of them, so the decoder counts
  `string` indices, not runes; counting runes shifts every entity after the emoji and the formatting
  slides off the words. `MessageEntityValidator` assumes the same unit.
* **Markup that does not round-trip degrades to plain text.** A span id the provider invented, an
  unbalanced tag, a span it emptied — each drops the entities and keeps the text. A bad offset is worse
  than lost formatting: the client draws nothing, or crashes.
* **The cache is not an optimisation.** DeepL bills per character and the free tier is 1 M a month, while
  Android translates every message of a chat it is translating, twenty at a time, and re-asks whenever its
  cache is dropped. Keyed by **text**, not by message, so a post forwarded into ten chats is translated
  once; Premium is part of the key because a non-Premium caller is answered without entities.
* **Batch limits are the clients' own.** Android caps a request at `MAX_MESSAGES_PER_REQUEST = 20` /
  `MAX_SYMBOLS_PER_REQUEST = 25000`, tdesktop at `kRequestCountLimit = 20` / `kRequestLengthLimit = 24 KiB`.
  `App__Translation__Max*PerRequest` must not go below those or an ordinary batch is refused as
  `INPUT_TEXT_TOO_LONG`.
* **`to_lang` arrives already mangled by the client.** Android normalises whatever the platform reports
  (`TranslateController.normalizeLanguage`: lowercase primary, uppercase region), so `pt-BR`, `zh-HANS`
  and `en-US` all turn up. DeepL refuses bare `EN` and `PT` outright (measured), and an unknown region is
  still that language — `de-AT` must translate. `TranslationLanguageMap` pins the 111 targets read from
  `/v2/languages?type=target` rather than fetching them per call.
* **`tone` is `formal` or `casual`; `neutral` is sent as absent** (tdlib `check_tone`). It becomes DeepL's
  `formality`, in the tolerant `prefer_more`/`prefer_less` spelling, and **only** for the fifteen targets
  that support it — the strict form is a 400 elsewhere. An unknown tone is ignored, not refused: the
  method documents no error for it.
* **406 `TRANSLATIONS_DISABLED` is the honest answer for a deployment with no provider**, and it comes
  with an `updateServiceNotification` because that is where the method says the description lives.
  DeepL's 456 (monthly quota) and 429 (rate limit) are both `TRANSLATE_REQ_QUOTA_EXCEEDED`; a rejected
  key is `TRANSLATE_REQ_FAILED` and is logged, never reported as the caller's mistake.
* **`translations_disabled` is per account, per peer**, so it cannot come from a mapper — `ChannelFullMapper`
  hardcoded it to `false`. It is set by the three full-info handlers, which know `input.UserId`, next to
  the existing per-caller `IChatWallPaperService`. Resolve the peer through `IPeerHelper` on both sides:
  `inputPeerSelf` normalises to `PeerType.Self`, and a write recorded as `PeerType.User` lands on a row
  nothing reads back. No update is pushed — no `update*` constructor carries the flag and every client
  re-reads it from the full info.
* **`channel.autotranslation` (flags2.15) is the channel-wide setting**, and nothing in this repo set it,
  so the toggle was invisible whatever was stored. It is also what lets a **non-Premium** member translate
  that channel at all (`TranslateController.isFeatureAvailable`). Enabling needs boost level
  ≥ `channel_autotranslation_level_min` (3) and `change_info` — Android puts the switch in
  `ChatEditActivity`, which an admin reaches, not only the owner. Disabling is **not** boost-gated: a
  channel that lost boosts must still be able to turn it off. Broadcast only; no client offers it for a
  supergroup.

```bash
# is the provider reachable, and how much of the month is left?
curl -s -H "Authorization: DeepL-Auth-Key $KEY" https://api-free.deepl.com/v2/usage

docker compose -p mytelegram logs messenger-command-server | grep -i translat
docker compose -p mytelegram exec -T mongodb mongosh tg --quiet --eval \
  'print(db.translation_texts.countDocuments({}), db.peer_translations_disabled.countDocuments({}))'
```

Probing it needs a throwaway Telethon script (temp dir, not `scripts/`) with two logins of the same
account; copy the connection and RSA registration block out of `scripts/verify_stickers.py`. Pick the
message ids for the `peer`+`id` form out of `eventflow-messagereadmodel` with
`Message: {$nin: ["", null]}` — a message sent by Telethon during the probe itself is stored on this
deployment with an **empty** `Message`, so translating it correctly returns an empty entry and looks like
a translation bug that is not one. Worth
asserting: `translateText(peer, id=[…])` returns **exactly** as many entries as ids, in order; the `text`
form works with no peer and comes back with repositioned entities on a Premium account and an empty
entity vector on a non-Premium one; a repeat call costs no DeepL characters (`/v2/usage` before and
after); `to_lang='xx'` is `ToLangInvalidError`, an unknown id `MsgIdInvalidError`, an empty list
`InputTextEmptyError`, 21 ids `InputTextTooLongError`; with `App__Translation__Enabled=false` the call is
`406 TRANSLATIONS_DISABLED` **and** an `updateServiceNotification` arrives; `togglePeerTranslations`
shows up as `translations_disabled` in `getFullUser`/`getFullChannel`/`getFullChat` **and** on the second
session; `channels.toggleAutotranslation` is `BoostsRequiredError` below level 3, and above it pushes
`updateChannel`, sets `channel.autotranslation` and lands a
`channelAdminLogEventActionToggleAutotranslation` in the admin log while disabling works unboosted; and
`help.getAppConfig` carries both `translations_*_enabled` as `"enabled"` and answers
`appConfigNotModified` when its own hash is re-quoted.

See https://corefork.telegram.org/api/translation

---

## Stickers

Everything lives in `Services/Stickers/`. The catalogue of sets is `eventflow-stickersetreadmodel`,
filled by `scripts/seed_stickers.py`; everything per-user is a plain collection (see the table above).

* **A hash a client sends is a hash the client computed.** For those, the server has to reproduce the
  client's algorithm, not invent one — `VectorHashHelper` is the shared
  [unsigned accumulator](https://corefork.telegram.org/api/offsets#hash-generation)
  (`MediaDataController.calcHash`, tdlib `get_vector_hash`). What goes into it differs per method and
  is not guessable: `allStickers` folds in **each set's own `stickerSet.hash`**
  (`calcStickersHash`, tdlib `get_sticker_sets_hash`), `featuredStickers` folds in **`set.id` plus an
  extra `1` per unread set** (`calcFeaturedStickersHash`, `get_featured_sticker_sets_hash`), and
  `recentStickers`/`favedStickers`/`stickers`/`foundStickers` fold in **document ids**. Get the input
  wrong and `*NotModified` can never fire; the tell is a method called far more often than its refresh
  interval.
* **`stickerSet.hash` is the server's to define, but only from the catalogue row.**
  `StickerSetHashHelper` hashes id, short name, count, `Version` and the ordered
  `(documentId, pack emoji)` pairs — deliberately nothing from the document rows, because
  `getAllStickers` cannot afford to load every document of every installed set on each poll, and the
  number it reports has to equal the one `getStickerSet` reports. A client caches whichever copy it saw
  last and then hashes its panel from that. Any edit that the ids and pack emoji do not express — a
  title, a thumbnail, a re-seed that only fixes per-document alts — must bump `Version`, which is why
  the seeder `$inc`s it instead of writing `1`.
* **A `stickers.*` response replaces the client's copy of the set.** They all return the full
  `messages.stickerSet` through `IStickerSetMapper.BuildFullAsync`; answering with empty
  `documents`/`packs`, as they used to, empties the pack in the client
  (Android `MediaDataController.putStickerSet`).
* **The per-sticker methods find the set by document.** `changeSticker`, `changeStickerPosition`,
  `removeStickerFromSet` and `replaceSticker` receive only an `InputDocument`;
  `IStickerSetStore.FindByDocumentIdAsync` is the lookup. They previously filtered
  `StickerSetId == documentId` and so answered `STICKERSET_INVALID` for every possible input.
* **`stickerPack` is the set's emoji index, grouped by emoji.** One pack per sticker — even with the
  right emoji — means only one sticker is ever found by it, because clients build their own
  emoji-to-sticker map straight from the vector. `StickerSetEditor.Rebuild` keeps `DocumentIds`,
  `Packs`, `Keywords` and `Count` consistent by construction.
* **Limits are enforced by the server, and the number must match what the client was told**
  (`stickers_faved_limit_*`, `config.stickers_recent_limit`): clients truncate a list to the limit
  *before* hashing it, so returning one entry too many breaks caching permanently. Past the limit the
  oldest entry is dropped; past the installed-set ceiling (appConfig `stickers_installed_limit`,
  default 200 — Telegram does not publish this one) the oldest sets are archived and the install answers
  `messages.stickerSetInstallResultArchive`.
* **Re-installing an archived set is how clients un-archive it** — there is no separate method.
* **`getArchivedStickers` is usually asked for the count alone**: Android calls it with `limit = 0`
  purely to number the "Archived stickers" row (`loadArchivedStickersCount`) and hides the row when the
  count is zero.
* **`config.preload_featured_stickers` has to stay off.** It asks clients to load the full sets behind the
  trending lists up front, and Android does the custom-emoji half with
  `loadStickers(TYPE_FEATURED_EMOJIPACKS)` — a constant of `6` indexing `MediaDataController.stickerSets`
  and `stickersByIds`, which are built with **six** slots (0..5). So the flag plus a non-empty
  `getFeaturedEmojiStickers` is `ArrayIndexOutOfBoundsException: length=6; index=6` on the UI thread a
  second after launch: a crash loop, not a degraded screen. The arrays are the same size upstream and real
  Telegram serves the flag unset (measured), so there is no version of this where enabling it helps.
* **`readFeaturedStickers` with an empty `id` vector means "clear the whole badge"** — Android sends it
  that way from `markFeaturedStickersAsRead` and only fills a single id when one set was opened. The
  request carries no masks/emojis flag, so the bare form clears both taxonomies.
* **Every list mutation pushes an update** (`IStickerUpdateNotifier`): without it a second device shows
  the old favourites, order and panel until its own hourly refresh. The `update_stickersets_order` flag
  on the send methods is the same story in reverse — `SentStickerProcessor` moves the set to the top and
  emits `updateMoveStickerSetToTop`, because the panel is re-read from `getAllStickers` and a client that
  reordered only locally loses it.
* **A nested TL `Id` is stored as `_id`.** The driver's automapper maps a member named `Id` to the
  `_id` element, including inside a subdocument, so `documentAttributeSticker.stickerset` is written as
  `{"_t": "TInputStickerSetID", "_id": …}`. The seeders wrote `"Id"`, which parses without error and
  yields `inputStickerSetID(id = 0)` — invisible inside a stickerset response, where the field is
  overwritten anyway, but in the flat lists it is a sticker whose pack cannot be opened.
  `StickerAttributeSerializer` accepts both shapes so no migration is needed; new writes use `_id`.
* **`messages.getAttachedStickers` needs the send path.** The sets come from
  `inputMediaUploadedPhoto.stickers` / `inputMediaUploadedDocument.stickers`, which nothing read before:
  `AttachedStickerRecorder` records them from `sendMedia`, `sendMultiMedia` and `uploadMedia`, and marks
  the media with `photo.has_stickers` / `documentAttributeHasStickers` — that flag is what makes a client
  offer the action at all.

```bash
# one-off: move installed sets out of the eventflow read model
MONGO_URL=mongodb://172.23.0.8:27017 python3 scripts/migrate_installed_sticker_sets.py --dry-run
MONGO_URL=mongodb://172.23.0.8:27017 python3 scripts/migrate_installed_sticker_sets.py

# set flags (official/masks/emojis/thumb) and the trending list, read from real Telegram.
# Do NOT use seed_stickers.py --import for this on a live deployment: it rebuilds emoji_groups,
# emoji_keywords and featured_emoji_sticker_sets from its own manifest and would wipe the emoji taxonomy.
TG_API_ID=... TG_API_HASH=... TG_SESSION=/root/sticker_seeder MONGO_URL=... \
  python3 scripts/seed_sticker_set_flags.py --download
MONGO_URL=... python3 scripts/seed_sticker_set_flags.py --import   # --dry-run supported

# end-to-end check: every list is read twice, the second time quoting the hash the server returned,
# so a missing *NotModified shows up as a failure. Needs the server's RSA public key (see the header).
TG_API_ID=... TG_API_HASH=... TG_SERVER_PUBKEY=server_pub.pem TG_PHONE=... MONGO_URL=... \
  python3 scripts/verify_stickers.py
```

See https://corefork.telegram.org/api/stickers

---

## Animated dice

`inputMediaDice` carries only an emoji; the **server** mints the outcome. One table owns the whole
surface — `Services/Dice/DiceEmojiHelper.cs`: emoji → set short name, highest value, winning
value/frame. Sending, `inputStickerSetDice` resolution and the `emojies_send_dice` /
`emojies_send_dice_success` config fields all read it, and a test asserts the table still matches
what `AppConfigHelper` actually emits (the config keeps its own generated copy because
`AppConfigHelper._hash` is a constant: change the emitted bytes without bumping it and clients sit on
`appConfigNotModified` forever).

* **An emoji outside the table is `EMOTICON_INVALID`.** Any string used to be accepted and rolled
  1..6, producing a `messageMediaDice` whose sticker set no client can resolve — a permanently blank
  bubble that logs nothing. The range is the server's job too: tdlib's `MessageDice::is_valid()`
  allows up to 6 for 🎲/🎯 and up to **1000** for the rest, then draws nothing past the end of the set.
  Values start at 1, because 0 is the client's "not rolled yet" sentinel.
* **A dice set has to satisfy two incompatible lookups at once.** tdlib indexes `documents`
  positionally (`sticker_ids_[value]`, index 0 = idle preview), tdesktop ignores the order and reads
  the keycap packs (`#⃣` → 0, `1⃣`..`6⃣` → 1..6). The seeded sets do both; a re-seed that reorders
  documents or drops the numeric packs breaks one family silently. `DiceStickerSetManifestTests`
  pins it. The slot machine is the exception: 21 documents, positional for everyone, its 1..64 value
  decoded as a bitfield into background/lever/three reels.
* **The right is `send_stickers`, not `send_games`** — tdlib refuses a dice under `can_send_stickers`
  ("Not enough rights to send dice to the chat") and Android gates on `canSendStickers`.
* **Nowhere but a plain send.** No edit, no album, no draft (`MEDIA_INVALID` each — tdlib marks the
  content non-editable, not groupable, not local), and no caption (dropped, as Android does itself).
  A forward keeps the value; sending the same emoji again re-rolls.
* **`messages.uploadMedia` is answered by the external file-server**, which returns a rolled dice and
  cannot be changed from here. The guard in this repo's `UploadMediaHandler` only covers a deployment
  without that image — same situation as `GetWebFileHandler`.
* **Revoke waits 24 hours in private chats** (`403 MESSAGE_DELETE_FORBIDDEN`), so a roll cannot be
  taken back. Saved Messages, groups and channels are exempt, matching
  `MediaDice::allowsRevoke`/`MessagesManager.cpp`. The check runs *before* `ClearMentionsAsync`,
  which is not reversible.
* **TON stake dice is not implemented.** `getEmojiGameInfo` answers `emojiGameUnavailable` — the
  honest answer, and exactly what clients gate the staking UI on — and `inputMediaStakeDice` is
  `MEDIA_INVALID` instead of silently becoming a message with no media.

Probing it against a running deployment needs a throwaway Telethon script (temp dir, not `scripts/`);
copy the connection and login block out of `scripts/verify_stickers.py`, which already registers this
server's RSA key. What is worth asserting, all of it verified once by hand: each of the six sets read
twice so a missing `stickerSetNotModified` on the re-quote shows up; `documents[i]` equal to the
document named by the `i` keycap pack; a roll per emoji inside its range; the caption coming back
empty; `EMOTICON_INVALID`, `EMOTICON_STICKERPACK_MISSING` and the four `MEDIA_INVALID` refusals; a
forward keeping the value; and `MESSAGE_DELETE_FORBIDDEN` on revoking a fresh private-chat dice.
Telethon humanizes error strings, so match on the error **class** name
(`MEDIA_INVALID` → `MediaInvalidError`).

See https://corefork.telegram.org/api/dice

---

## Animated emojis

Three separate surfaces, all served from here: the animated emoji itself, the sound it plays when
clicked, and the reaction animation the *other* participant sees.

* **The two special sets are mirrored whole and must stay identical to prod**: `AnimatedEmojies`
  (`inputStickerSetAnimatedEmoji`) is 599 documents / 580 packs, `EmojiAnimations`
  (`inputStickerSetAnimatedEmojiAnimations`) 121 / 124, `EmojiGenericAnimations` 6 / 1 — measured
  against the live service. `StickerSetStore.SpecialShortNames` maps the parameterless
  `InputStickerSet` constructors onto those short names.
* **`EmojiAnimations` carries a keycap pack (`1⃣`) listing every document, and that is not junk.**
  tdlib picks which animation to play by looking for a keycap-number emoji among a sticker's *pack*
  emoticons (`get_emoji_number`, exactly `'0'..'9'` + U+20E3) and finds the candidates by comparing
  the *document's* `alt` to the clicked emoji (`get_animated_emoji_click_stickers`). So the `alt` has
  to be the bare emoji and the numeric packs have to survive every re-seed: the `i` index a client
  sends in the interaction payload is that keycap number, and dropping the pack makes every click a
  no-op.
* **`emojies_sounds` is per session and cannot live in `AppConfigHelper.g.cs`.** The map hands out an
  `access_hash` that clients quote back in `upload.getFile`, and document access hashes here are
  minted from the caller's `AccessHashKeyId` (`AccessHashHelper2`), which the closed file-server
  validates. So `GetAppConfigHandler` appends the key per caller through `IEmojiSoundAppConfigBuilder`
  and folds its hash into the config hash — otherwise a client that re-logs in is answered
  `appConfigNotModified` while holding access hashes that download nothing. Real Telegram can publish
  one constant per document; this server cannot.
* **All three fields of a sound are `jsonString`.** tdlib's `ConfigManager` skips any member of the
  object that is not a string and then rejects the entry for the missing id; Android
  (`MessagesController.applyAppConfig`) casts to `TL_jsonString` and decodes the reference with
  `Base64.URL_SAFE`. A numeric `id` is silently discarded by every client. The reference is unpadded
  base64url (`is_base64url` rejects some padded lengths); Telegram currently ships it empty, we ship
  the document's real one.
* **Nine sounds, copied verbatim** (🎃 ⚰ 🧟 🧟‍♂ 🧟‍♀ 🍑 🎊 🎄 🦾, ~4–7 KB Ogg each), stored as plain
  `audio/ogg` documents that belong to no sticker set — a client never fetches the `document` object
  for a soundbite, tdlib registers the id as a bare `FullRemoteFileLocation(FileType::VoiceNote, …)`.
  An emoji whose document row is missing is dropped rather than advertised.
* **`sendMessageEmojiInteraction.msg_id` must be translated, because private chats number messages per
  user.** The clicking client names the message by *its own* id, the receiving client resolves it in
  *its own* box, so relaying the action verbatim delivers a healthy-looking `updateUserTyping` that
  points at an unrelated message — nothing is drawn and nothing is logged anywhere.
  `IEmojiInteractionMsgIdMapper` (in `SetTypingHandler`, private chats only) reuses
  `GetReplyToMsgIdListQuery`, the same mapper `sendMessage` uses for reply ids, and drops the update
  instead of failing the call when the message cannot be mapped. Verified: A's `32002` arrives at B as
  B's own `52`, and back. Group/channel peers stay a plain passthrough — one fan-out update cannot
  carry a different id per member, and clients only send interactions in private chats.

```bash
# 1. download from real Telegram (9 sounds), 2. import bodies + rows (--dry-run supported)
TG_API_ID=... TG_API_HASH=... TG_SESSION=/root/sticker_seeder \
  python3 scripts/seed_emoji_sounds.py --download
MONGO_URL=mongodb://172.23.0.8:27017 MINIO_ENDPOINT=172.23.0.10:9000 \
MINIO_ACCESS_KEY=... MINIO_SECRET_KEY=... \
  python3 scripts/seed_emoji_sounds.py --import
```

See https://corefork.telegram.org/api/animated-emojis

---

## Emoji categories and animated emoji

The tabs above the GIF/sticker/emoji grid are **animated custom-emoji documents**, not system emoji.
Android's `EmojiView.updateGifTabs()` looks each entry of `appConfig.gif_search_emojies` up with
`MediaDataController.getEmojiAnimatedSticker`, which searches only the `AnimatedEmojies` pack loaded via
`messages.getStickerSet(inputStickerSetAnimatedEmoji)`; a miss falls back to the static system glyph,
which is what "эмодзи как дефолт" looks like. The category bar inside the search field is the same idea
through `messages.getEmojiGroups` → `emojiGroup.icon_emoji_id` → `messages.getCustomEmojiDocuments`.

* **Icons all come from one dedicated set, `EmojiCategories`** (`emojis = true`, `text_color = true`, 36
  documents, all `free = false`), matching official Telegram — measured against the live service. Borrowing
  icons from whatever custom-emoji set happens to be seeded gives semantically wrong tiles (a clown for
  "Smileys & People"). `text_color` is what makes clients recolour them to the theme.
* **The search taxonomy is not the keyboard taxonomy.** `getEmojiGroups` serves Love, Approval,
  Disapproval, Cheers, Laughter, Astonishment, Sadness, Anger, Neutral, Doubt, Silly — not
  "Smileys & People / Animals & Nature / …". Each of the four methods serves a different list, and
  `emojiGroupPremium` appears only in the sticker taxonomy. `scripts/seed_emoji_categories.py` copies all
  four verbatim; `EmojiGroupsAppService` sorts on `Order`, which preserves the served order.
* **A category whose icon document is missing must be dropped, not shipped**: TDLib discards it
  (`EmojiGroupList::get_emoji_categories_object`), so iOS/Desktop lose the category while Android draws a
  blank tile.
* **`alt` belongs to the document, not to the pack.** Telegram's `stickerPack.emoticon` carries no U+FE0F
  while the documents' `alt` does (207 of 852 seeded documents). Deriving `alt` from the pack strips it;
  Android copes because it strips FE0F on both sides, tdlib-based clients compare raw and miss.
  `GetStickerSetHandler.PreferStoredAlt` keeps a stored alt and only falls back to the pack emoticon.
* **`stickerSet.hash` must be non-zero and content-derived** (`StickerSetHashHelper`). Zero is the
  client's "nothing cached" sentinel, so a set answered with `hash = 0` is re-fetched on every poll.
  It must exclude the per-session `access_hash`/`file_reference`, or no two sessions ever agree.

```bash
# 1. download from Telegram (reuses an authorized Telethon session)
TG_API_ID=... TG_API_HASH=... TG_SESSION=/root/sticker_seeder \
  python3 scripts/seed_emoji_categories.py --download
# 2. import the icon set + taxonomy, 3. repair alt values (--dry-run to preview)
MONGO_URL=mongodb://172.23.0.8:27017 MINIO_ENDPOINT=172.23.0.10:9000 \
MINIO_ACCESS_KEY=... MINIO_SECRET_KEY=... \
  python3 scripts/seed_emoji_categories.py --import
  python3 scripts/seed_emoji_categories.py --fix-alts
```

Clients cache `TYPE_EMOJI` in `stickers_v2` and refresh it at most hourly
(`MediaDataController.checkStickers`), so after a re-seed either wait an hour or clear the client cache.

### The curated pickers (`account.getDefault*Emojis`)

Three methods hand out lists of custom-emoji ids rather than sets: `getDefaultProfilePhotoEmojis`
(what you can wear as an avatar), `getDefaultGroupPhotoEmojis` and `getDefaultBackgroundEmojis`
(the pattern behind an accent colour). They are **curated by the server** — nothing derives them from
the installed sets — so they are copied from Telegram verbatim: 206 / 208 / 30 ids drawn from 41
packs, measured against the live service. Stored in `default_emoji_lists`, served by
`IDefaultEmojiListAppService`, seeded by `scripts/seed_default_emoji_lists.py`
(`--download` then `--import`, both idempotent, `--dry-run` supported).

* All three used to answer an empty `emojiList` with `hash = 0`, which is why those pickers came up
  blank while the rest of the emoji UI worked.
* **`emojiList.hash` is the server's to define and must not be zero** for a non-empty list:
  `MediaDataController.loadAvatarConstructor` quotes it straight back (`req.hash = emojiList.hash`),
  so zero — the "nothing cached" value — could never match. `EmojiListHashHelper` runs the
  [documented algorithm](https://corefork.telegram.org/api/offsets#hash-generation) over the ids with
  an **unsigned** accumulator; `MessageSearchMongoHelper.CalcHash` shifts a signed one and disagrees
  with every client. An empty list hashes to 0 on purpose, so a client with an empty cache is never
  told its nothing is current.
* **Android re-checks at most once every 24 hours** and caches the response — including an empty one —
  in the `avatar_constructor<account>` preferences. After seeding, a client that already asked keeps
  the blank picker for up to a day unless its data is cleared.
* An id whose document is missing is **dropped** rather than served: `getCustomEmojiDocuments` would
  not resolve it and the client would draw a blank tile.
* The referenced packs are mirrored **whole**, so long-pressing a tile opens the same pack Telegram
  shows. One of Telegram's own sets (`7173162320003085`) is unresolvable on Telegram itself, so its
  documents are imported alone and keep that dangling reference, exactly as Telegram serves them.
* Documents are imported with `free = true` although Telegram marks most of them `free = false`
  (Premium-only): a client honours that by locking the tile, which on a server with no Premium would
  leave the picker as useless as an empty list.

See https://corefork.telegram.org/api/emoji-categories and
https://corefork.telegram.org/api/custom-emoji

---

## Custom emoji in messages

`messageEntityCustomEmoji` carries only a `document_id`; everything a client draws comes back from
`messages.getCustomEmojiDocuments`, and the entity itself is checked on the way in by
`MessageEntityService.ProcessCustomEmojiAsync`.

* **A malformed entity is ignored, not refused.** The API says the entity "must wrap exactly one
  regular emoji (the one contained in `documentAttributeCustomEmoji.alt`) …, otherwise the server
  will **ignore** it". So an unknown `document_id`, a `document_id` of 0, a document that is not a
  custom emoji, and text that does not match `alt` all drop the entity and let the text through.
  Answering `DOCUMENT_INVALID`/`EMOTICON_INVALID` instead — which is what this used to do — means a
  forward carrying a stale id, or a client whose sticker cache was cleared, cannot send at all.
  Where the referenced set holds the same emoji under another document the id is repointed rather
  than dropped.
* **`message_animated_emoji_max` is the server's to enforce.** It is advertised through
  `help.getAppConfig` (100 here) and documented as the maximum that may be attached, but no client
  checks it — neither tdlib (`MessageEntity.cpp`, `OptionManager.cpp`) nor Android
  (`MessagesController`, `ChatActivityEnterView`) reads the field. Past the limit the extra
  entities are dropped in reading order, same "ignore" semantics as above. With the current numbers
  the check cannot fire — `MessageEntityValidator.MaxEntities` is also 100, so 101 custom emojis are
  already `ENTITIES_TOO_LONG` — it binds as soon as either number moves.
* **`searchCustomEmoji`'s hash is the client's, computed by the client.** tdlib sends
  `get_recent_stickers_hash(found_stickers.sticker_ids_)` — the documented
  [hash generation](https://corefork.telegram.org/api/offsets#hash-generation) over document ids in
  the order the server returned them (`StickersManager::reload_found_stickers`), so
  `EmojiListHashHelper`/`VectorHashHelper` is the only correct answer. It used to be FNV-1a, which
  no client could ever match: `emojiListNotModified` never fired and every tdlib client re-fetched
  the whole id list every 300 s per searched emoji.
* **`getCustomEmojiDocuments` answers positionally.** Duplicates and order belong to the client, so
  only the Mongo query is deduped; the request is capped at 200 ids, the number tdlib marks as the
  server-side limit (`MAX_GET_CUSTOM_EMOJI_STICKERS`) and splits larger requests against.
* **`free = true` on every seeded custom emoji.** Clients lock a non-free tile behind Premium, and
  Android marks the *whole* set premium if one document is not free
  (`MessageObject.isPremiumEmojiPack`), so copying Telegram's `false` through locked `StatusPack`
  and `Topics` outright. Same decision already taken for `account.getDefault*Emojis`.
  `scripts/migrate_custom_emoji_free_flag.py` repairs rows written before that (`--dry-run`).
* **A stickerset reference inside an attribute is stored as `_id` *or* `Id`** — the driver maps a
  member named `Id` onto `_id` even in a subdocument, so both shapes are in the collection.
  `CustomEmojiAttributeHelper` and `StickerAttributeSerializer` both accept either; reading one only
  yields `inputStickerSetID(id = 0)`, invisible until the pack refuses to open.

### Emoji keywords

`emoji_keywords` holds Telegram's own localized lists, copied verbatim by
`scripts/seed_emoji_keywords.py` — 4283 keywords for `en`, 5326 for `ru` (measured). It used to be a
by-product of `seed_stickers.py`, synthesized from stickerset titles and pack emoticons: 124 English
rows whose keywords were mostly the emoji themselves, so searching an emoji by word found nothing.
`seed_stickers.py` no longer touches the collection.

* **`Version` is a revision of the language, not a row counter.** Every row of a language carries
  the `version` Telegram reported. Numbering rows 1..N makes the "version" a client stores the index
  of the last keyword, and a re-seed producing fewer rows can then never reach it through
  `getEmojiKeywordsDifference`.
* **`getEmojiKeywordsLanguages` only names languages that have keywords** (plus `en`, which it is
  documented to always include). A language it claims is a language the client then fetches and
  caches empty — Android for an hour (`MediaDataController.fetchNewEmojiKeywords`).
* **Telegram serves a few keywords twice, differing by a trailing space** ("magic " and "magic").
  Clients trim what the user typed, so the seeder merges them.

```bash
TG_API_ID=... TG_API_HASH=... TG_SESSION=/root/sticker_seeder \
  python3 scripts/seed_emoji_keywords.py --download        # TG_EMOJI_LANGS defaults to "en,ru"
MONGO_URL=mongodb://172.23.0.8:27017 python3 scripts/seed_emoji_keywords.py --import  # --dry-run ok
```

See https://corefork.telegram.org/api/custom-emoji

---

## Message drafts

A draft is stored on `DialogAggregate` (`DraftSavedEvent` / `DraftClearedEvent`) and read back from
`DraftReadModel` (`getAllDrafts`, `forumTopic.draft`, `monoForumDialog.draft`) and `DialogReadModel`
(`dialog.draft`). Everything else is `SaveDraftHandler`, `ClearAllDraftsHandler` and
`DraftDomainEventHandler`.

* **`updateDraftMessage` is not optional.** Syncing drafts between devices is the whole point, and
  nothing else does it: Android asks for the full list exactly once per account
  (`UserConfig.draftsLoaded` is persisted forever), and tdlib's `clear_all_draft_messages` drops only
  *secret chat* drafts locally — for every cloud dialog it waits for the server to send
  `draftMessageEmpty`. Push through `DomainEventHandlerBase.PushMessageToPeerAsync` rather than
  `IObjectMessageSender` directly, so the update is stored with a `globalSeqNo` and a session that was
  offline still gets it from `updates.getDifference`; `updateDraftMessage` carries no `pts`. The
  originating session is excluded — it applied the draft locally and an echo rewrites the text the user
  is typing (Android posts `newDraftReceived`).
* **The peers travel with the updates.** tdlib feeds `getAllDrafts` into its update manager and repairs
  a draft for a dialog it does not know with `getPeerDialogs`, but only when it has read access to the
  peer (`MessagesManager::on_update_dialog_draft_message`) — that is, only when the user or channel came
  with the answer. `PeerType.Self` is a user too; filtering on `PeerType.User` alone leaves the Saved
  Messages draft unnamed.
* **An empty `saveDraft` is a clear, not an empty draft.** That is how every client drops a cloud draft
  (tdlib `SaveDraftMessageQuery`, Android `MediaDataController.saveDraft`). Empty means: no text, no
  media, no reply target and no `suggested_post`; an `effect` alone is not a draft. A reply with no text
  *is* a draft.
* **`reply_to` carries three unrelated things**: the message being replied to, the forum topic
  (`top_msg_id`) and the monoforum topic (`monoforum_peer_id`). A `reply_to_msg_id` of 0 is **not** a
  reply — tdlib clears a topic draft by sending exactly that, so treating it as one stores a draft that
  can never be cleared again.
* **One draft per topic** (`DraftTopicKey`): the chat level draft keeps the bare `DialogId` as its read
  model id, a topic draft gets `_t{topMsgId}` / `_m{savedPeerId}`. Clients read which one an update is
  about from `top_msg_id` / `saved_peer_id`; tdesktop sends `top_msg_id` for topic drafts
  (`Data::ReplyToForMTP`), Android does not, so a topic draft written from Android is a chat level draft.
* **The owner and the peer come from the command, never from `_state`.** Typing into a chat you have
  never messaged is a draft on a dialog that does not exist yet; reading them off the empty state stored
  it under owner 0 with no peer, invisible to `getAllDrafts`, which filters by owner.
* **`clearAllDrafts` clears through the dialog**, not by deleting draft rows: deleting them left
  `dialog.draft` in place and the next `getDialogs` handed every draft straight back. All topics of one
  dialog travel in one `ClearDraftsCommand` because a `DistinctCommand` hashes **only** the request's
  `msg_id` (not the aggregate id), so a second command for the same dialog in the same request is
  silently skipped.
* **A clear emits only for topics that actually hold a draft.** Clients set `clear_draft` on practically
  every send, and an unconditional event would push a `draftMessageEmpty` to every other session on
  every message.
* **`clear_draft` on send belongs to the user, not to the message box.** The outbox item of a channel or
  group message is owned by the peer itself, so addressing the dialog by `OutboxMessageItem.OwnerPeer`
  cleared a dialog nobody holds a draft in — the draft survived every send in a group. Use
  `RequestInfo.UserId`.
* **`draftMessage.media` is an `InputMedia`**: it is echoed back to the clients, never uploaded, and in
  practice only ever `inputMediaWebPage` (the manual link preview). Registering it on the file server, as
  `saveDraft` used to, uploaded media on every keystroke for a value nothing ever read. A dice stays
  `MEDIA_INVALID` (see Animated dice).
* **`MSG_ID_INVALID` is deliberately not enforced** for the reply target: a draft is not a message, and
  refusing one whose target was deleted makes the draft impossible to save at all, on every keystroke.

Probing needs a throwaway Telethon script (temp dir, not `scripts/`) with two logins of the same
account — A writes, B watches for `updateDraftMessage`. `auth.signIn` flood-waits after a handful of
logins; rather than logging in again, build the session from an auth key that is already signed in
(`eventflow-authkeyreadmodel.Data` → `session.auth_key = AuthKey(bytes)`). Worth asserting:
`getAllDrafts` returns the draft *and* names its peer, the other session gets `draftMessage` /
`draftMessageEmpty`, `dialog.draft` appears and disappears, a forum topic draft and the chat draft
coexist, `forumTopic.draft` is filled, sending into a topic clears that topic only, and a send with no
draft pushes nothing.

See https://corefork.telegram.org/api/drafts

---

## Dialog folders

Four surfaces on one API page: the tab folders (dialog filters), folder tags, shared folders (chatlists)
and peer folders (the archive). Services live in `Services/Folders/`; the folders themselves are
`DialogFilterAggregate`, everything per user is `DialogFilterSettingsAggregate`
(`eventflow-dialogfiltersettingsreadmodel`: `Order`, `TagsEnabled`, `ArchivePinned`).

* **The order of `getDialogFilters` is the contract.** Clients adopt the vector verbatim and number their
  own tabs by position (Android `MessagesStorage.checkLoadedRemoteFilters` assigns `filter.order` from the
  index), so `updateDialogFiltersOrder` has to store it — it used to answer `boolTrue` and drop the vector,
  which undid every reorder on the next start. The vector includes **`0` for `dialogFilterDefault`**
  ("All chats" can be moved), so id 0 owns a slot without owning a folder; a folder created after the last
  reorder is appended, lowest id first.
* **Folder ids below 2 are reserved.** Clients allocate from 2 upwards (`FilterCreateActivity`), 0 is the
  default folder, and `messages.updateDialogFilter` now answers `FILTER_ID_INVALID` below that instead of
  storing a folder that shadows "All chats".
* **`tags_enabled` is per user and behind the subscription.** The live service answers `false` for an
  account without one (measured); it was hardcoded `true` here, which turned folder tags on everywhere,
  and `toggleDialogFilterTags` stored nothing so the toggle could never be turned off.
  `updateDialogFilters` is pushed only when the value actually changed, as the API states.
* **An imported folder is a `dialogFilterChatlist`, and so is one whose owner exported a link.** Android
  reads the pair (constructor, `has_my_invites`) as "shared folder" / "I administer this shared folder";
  the converter used to emit `dialogFilter` for everything and `updateDialogFilter` with a
  `dialogFilterChatlist` threw `NotImplementedException`, which is exactly what a client sends when
  renaming an imported folder. `has_my_invites` is derived per request from `chatlist_invites`.
* **The identity of an imported folder is the slug, not the exporter's `filter_id`.** That number belongs
  to the exporter's account: reusing it overwrote whichever folder of the importer carried the same
  number, and `checkChatlistInvite` reported "already joined" for an unrelated folder.
  `joinChatlistInvite` allocates a free id (`IDialogFilterIdAllocator`) and stores `ImportedFromSlug`.
* **`joinChatlistInvite` must answer with the `updateDialogFilter` it produced** — Android scans the
  returned updates for it to learn the folder id and scroll to the new tab (`FolderBottomSheet`), so an
  empty `updates` leaves the user with nothing to look at. It also joins the channels it added
  (`IChatlistMembershipService`, with `ReqMsgId = 0` so the join saga does not answer this request, and one
  `TempId` per channel so the `msg_id` based command dedupe cannot collapse the batch).
* **The three update methods are a diff against the link**: `getChatlistUpdates` answers the link's peers
  minus the folder's minus the dismissed ones (`chatlist_hidden_updates`), `joinChatlistUpdates` accepts
  only peers that diff currently offers, `hideChatlistUpdates` remembers the rest. All three used to answer
  empty, so a shared folder never picked up a chat its owner added later.
* **Only folders 0 and 1 exist for peers** — "no other folder_id is allowed at the moment" — and
  `folders.editPeerFolders` answers `FOLDER_ID_INVALID` for anything else. A peer with no dialog row is
  dropped: `DialogAggregate.UpdateDialogFolder` asserts the dialog exists, so the command failed, the saga
  kept waiting for the event it counts and **the request was never answered at all**.
* **An absent `folder_id` means folder 0** (measured: `getDialogs()` and `getDialogs(folder_id=0)` are the
  same answer, archived chats only under 1), and a dialog that was never archived stores no `FolderId` —
  so the main list matches `null` too. Without that, archiving a chat left it in both lists.
* **`updateFolderPeers` also goes to the other sessions.** The saga consumes a `pts` for it, so answering
  only the caller left every other device with a gap `updates.getDifference` can never fill.
* **`dialogFolder` is served only for a pinned archive.** The live service sends none for an unpinned one
  (measured with 8 archived chats) and Android builds the row locally
  (`ensureFolderDialogExists`); `toggleDialogPin` with an `inputDialogPeerFolder` stores the flag, and the
  push carries no `order` so clients re-read `getPinnedDialogs` instead of dropping their other pins.
* **`getSuggestedDialogFilters` serves six entries and suppresses the ones already built**, comparing flag
  sets exactly — measured: an account with groups-only, channels-only and bots-only folders was offered
  neither, but still got `Personal` while owning contacts-only *and* non-contacts-only folders. `Unread` and
  `Personal` are verbatim; the other four descriptions are extrapolated from them and are the one part of
  the surface that is not measured (a fresh prod account with no folders would show the rest).
* **Pushes exclude `RequestInfo.PermAuthKeyId`, not `AuthKeyId`**: with PFS a request arrives on a
  temporary key, so excluding the temporary id fails to exclude the originating session and it is told
  about the folder it just wrote itself.

See https://corefork.telegram.org/api/folders and
https://corefork.telegram.org/api/links#chat-folder-links

---

## Top peer rating

The frequently-messaged row in search, the "@" inline strip, the mini-app strip and the call
destinations are one surface: `contacts.getTopPeers`, `resetTopPeerRating`, `toggleTopPeers`.
Everything lives in `Services/TopPeers/`; per-user state is `top_peers_settings` (opt-out),
`top_peers_excluded` (resets) and `top_peer_usage` (recorded uses, TTL = the 90-day rating window).

* **The category order is a wire contract.** tdlib asks for every category at once and hashes
  `get_vector_hash` over the bare peer ids of **all** its cached categories concatenated in
  `TopDialogCategory` enum order (`do_get_top_peers`), so `TopPeerCategoryHelper.WireOrder` reproduces
  that order — correspondents, botsPM, botsInline, **groups, channels, phoneCalls**, forwardUsers,
  forwardChats, botsApp. Real Telegram serves them in exactly that order (measured). Emit them in any
  other order and the hash can never match.
* **The hash is the client's, computed by the client**, and real Telegram folds exactly the ids it
  returned, in the order it returned them, with the
  [documented unsigned accumulator](https://corefork.telegram.org/api/offsets#hash-generation) —
  measured: `getTopPeers(correspondents, limit=64)`, re-quoted with that fold, answers
  `topPeersNotModified`, and the same fold over the reversed list does not. Truncation does not change
  it (the category had `count=109` behind a `limit=64`). Only two client families send a real hash:
  tdlib (all categories at once) and tdesktop (`HashInit/HashUpdate/HashFinalize` over
  `peerToUser(...).bare`, `take 64`). Android, iOS, macOS, tweb and telegram-tt send `0`.
  `TopPeersHashHelper` therefore folds through `VectorHashHelper`;
  `MessageSearchMongoHelper.CalcHash` shifts a **signed** long and disagrees with every client as soon
  as the accumulator goes negative.
* **We answer every requested category, empty ones included — real Telegram does not** (measured: nine
  flags, seven categories back, `botsPM` and `groups` simply absent). This is a deliberate deviation:
  tdlib clears its cached copy only for the categories present in the response, so once a category
  empties out, an omitted one keeps stale ids in the vector tdlib hashes and its
  `topPeersNotModified` can never fire again. No client minds an empty category — tweb guards on
  `categories.length`, tdesktop compares the constructor, telegram-tt looks the category up by type,
  and Android's catch-all branch just sets empty hints. Revert by skipping empty categories in
  `GetTopPeersHandler` if matching prod byte-for-byte ever matters more.
* **`getTopPeers` flood-waits hard on real Telegram** — a handful of calls in a minute bought a
  3389-second wait. Budget one or two calls per probe run, or the cross-category comparison cannot be
  finished at all.
* **`rating` is on the clients' scale, or their local increments are meaningless.** Clients add
  `exp((used - rating_timestamp) / config.rating_e_decay)` per use on top of what the server sent
  (tdlib `rating_add`, Android `Math.exp(dt / ratingDecay)`), so the server rating is
  `Σ exp((date - now) / rating_e_decay)` with the very same constant —
  `TopPeerRatingConstants.RatingEDecaySeconds`, which `ConfigConverter` also emits, so the two cannot
  drift. `count × exp(-Δ/30 days)` is not that number. tdlib also gates story display on the absolute
  value (`MIN_STORY_RATING = 10`, correspondents only).
* **A reset is per category.** Android sends `topPeerCategoryCorrespondents` from `removePeer`,
  `BotsInline` from `removeInline`, `BotsApp` from `removeWebapp`; iOS and telegram-tt likewise.
  Ignoring `category` means dismissing a bot from the inline strip also erases it from the hints row.
  Rows written before this carry no `Category` and are still read as "every category".
* **A counter the server owns is deleted; a message-derived rating is remembered.** Resetting
  `botsInline`/`botsApp`/`phoneCalls`/`forward*` drops the `top_peer_usage` rows, so the peer may climb
  back — which is what "reset the rating" means. Resetting correspondents/botsPM/groups/channels has to
  persist an exclusion, because the messages behind it are still there and the next refresh would undo it.
* **The five categories no message expresses are recorded explicitly.** `sendInlineBotResult` (the pick,
  not the query — clients fire one per keystroke), the three `requestWebView` methods, `discardCall`
  (both parties, once per call) and `forwardMessages` (once per action, before `drop_author` nulls the
  header out) call `ITopPeerUsageRecorder`. Deriving them from messages ranked them by conversation
  volume instead, and `botsInline` was every bot the user had ever messaged — Android feeds that
  category straight into the "@" strip, so a bot with no inline mode there is a suggestion that cannot
  work. `botfather-bot-state.InlineEnabled` is the filter.
* **Saved Messages and deleted accounts are not correspondents** (Android drops the self peer on both
  read and write), and `PeerType.Chat` never appears: every group here is a channel, and nothing in this
  repo can build a legacy `chat` object to accompany a `peerChat`.
* **`bots_guestchat` (flags.17, `topPeerCategoryBotsGuestChat`) is not in layer 222**, and
  `MyTelegram.Schema` is generated — a client asking for that flag alone gets `TYPES_EMPTY`. tdesktop's
  guest-bot strip does exactly that; iOS pairs it with `bots_inline` and is unaffected.
* **The rating is cached in process for 60 s** (`ITopPeerRatingCache`) and invalidated on every use,
  reset and toggle: tdesktop re-requests on every search-field open (10 s floor) and tdlib re-syncs on
  demand, so this is not a once-a-day call. `idx_message_owner_out_date` covers the aggregation.
  The invalidation is per process, and the recording happens in **command-server** while
  `getTopPeers` is served by **query-server** — so a use is invisible for up to the TTL on the read
  side (measured: a forward appeared 65 s later with rating 0.999962, i.e. exactly
  `exp(-90 / 2419200)`). Harmless for a list clients refresh daily; anything that needs it immediately
  would have to invalidate over RabbitMQ.
* **Both dispatch paths of a forward have to record.** `ForwardMessagesHandler` leaves through
  `StartForwardMessagesCommand` and returns for every ordinary forward; only a scheduled or monoforum
  forward reaches the tail of the method. Recording only at the tail looked correct and silently counted
  nothing — the tell was a `FwdHeader` message in `eventflow-messagereadmodel` with no matching
  `top_peer_usage` row and no warning anywhere.

See https://corefork.telegram.org/api/top-rating

---

## Wallpapers

Two different things share one name. **The catalogue** (`wallpapers`) is what exists on the server;
**the list** (`user_wallpapers`) is what one account sees, and `account.getWallPapers` answers the
second. Everything else is `Services/WallPapers/`: `IWallPaperCatalog` owns the catalogue and is the only
place that builds a `WallPaper` constructor, `IUserWallPaperStore` owns the list.

* **`getWallPapers`' hash is the client's, computed by the client.** Android folds its own cached ids with
  `MediaDataController.calcHash` and sends that (`WallpapersListActivity.loadWallpapers`), so the server
  has to reproduce it from the same ids **in the order it served them** — `WallPaperListHashHelper` over
  `VectorHashHelper`. tdesktop quotes the server's value back (`Session::setWallpapers`) and tdlib always
  sends `0`, so Android is the only one that constrains the algorithm. It used to be `System.HashCode`,
  which is seeded randomly per process: the value changed on every restart, never matched Android's, and
  the list was re-downloaded on every poll. Android also skips ids `< 0` when folding, so a served id must
  be positive.
* **The list is per account, and that is what makes three of the six methods observable.**
  `saveWallPaper(unsave: true)` removes a wallpaper "including preinstalled wallpapers", so removing one
  leaves a **tombstone** (`Removed: true`) — the list is otherwise rebuilt from the catalogue on every
  call and the wallpaper came straight back. `resetWallPapers` drops the saved rows *and* the tombstones.
  `getWallPapers` used to answer with the whole catalogue for everybody and never read `user_wallpapers`
  at all, so unsave and reset were no-ops as far as any client could tell.
* **`Listed` is not the `default` flag.** Real Telegram serves **83** wallpapers — 45 `image/jpeg`, 30
  `application/x-tgwallpattern` patterns, 8 fills — of which only 76 carry `default` (measured, and the
  seven that do not sit at the top of the list). So the wire flag describes the wallpaper and `Listed`
  decides membership of the starting list; using `IsDefault` for both would drop seven wallpapers.
* **An empty list is an empty list**, never `wallPapersNotModified`, and `notModified` is only ever an
  answer to a non-zero hash: zero is what a client sends when it has nothing cached.
* **What `save`/`install` must refuse is a wallpaper the server does not have, not a constructor.** Fill
  wallpapers "cannot be saved to the server … clients should install and keep track of them only
  locally", and a client generates one with `id = 0`. But Android removes a *preinstalled* fill wallpaper
  by sending `inputWallPaperNoFile{id}` with `unsave` (`WallpapersListActivity`), so refusing that
  constructor outright breaks the documented removal path. `WallPaperInputResolver` therefore tests
  whether the id names a row.
* **`uploadWallPaper` goes through `IMediaHelper.SaveMediaAsync`** with an `inputMediaUploadedDocument` —
  the same gRPC route `sendMedia`, `uploadMedia`, `photos.uploadProfilePhoto` and `channels.editPhoto`
  take, and the file server writes the `eventflow-documentreadmodel` row. It used to answer
  `documentEmpty` wrapped around the *upload* file id and create no document at all: tdesktop logs
  "Got wallPaperNoFile after account.UploadWallPaper" and applies nothing, Android has no thumbnail, and
  `getWallPapers` drops the row because the document does not exist. `inputFileBig` is accepted too — a
  wallpaper past 10 MB arrives that way and used to be `WALLPAPER_FILE_INVALID`.
* **`account.uploadWallPaper` has two constructors, and both have to be served.** Layer 224 defines
  `#e39a8f03` with a `for_chat` flag — what Telethon and tdesktop send — while the generated
  `LatestLayer` request is the older `#dd853661`, which is what this fork's Android client sends. A
  constructor with no schema class makes `HandlerHelper.TryGetHandler` throw `NotImplementedException`
  inside the fire-and-forget `Task.Run` of `DefaultDataProcessor`: **the request is never answered and the
  client hangs forever**, leaving only a `Unsupported request, objectId: e39a8f03` warning. The newer form
  is therefore served through the `LayerN` triple (schema class + `IRequestConverter` + a
  `ForwardRequestToNewHandler`), the same way alternate constructors are served elsewhere.
* **`for_chat` is accepted and ignored.** The API says it "must be set when uploading wallpapers to be
  used with messages.setChatWallPaper", but Android uploads a chat wallpaper without it
  (`MessagesController.uploadWallpaper` sets no flags) while tdesktop always sets it
  (`background_preview_box.cpp`). Enforcing it would refuse what the official client does, so every
  upload is saved to the uploader's list instead.
* **`pattern` is inferred, not received.** The request carries no flag: a pattern is
  `application/x-tgwallpattern`, or a PNG that arrives with a background colour (tdlib uploads patterns as
  `image/png`, Android always sends `image/jpeg`). Read off the clients, not measured against prod.
* **The declared mime has to match the bytes.** The file server decodes the body to make the thumbnail, so
  a TGV pattern uploaded as `image/jpeg` comes back `FILE_ID_INVALID` from *its* side, not
  `WALLPAPER_MIME_INVALID` from this one. Verified both ways: 30 of Telegram's 83 wallpapers are TGV
  (`1f8b` gzip), and uploading one as `application/x-tgwallpattern` succeeds and comes back with
  `pattern` set.
* **`creator` means "the caller made this one"**, so it is `CreatedBy == input.UserId` rather than a
  stored flag. All three read methods dropped it; Android copies it when applying a wallpaper it
  received.
* **A wallpaper whose document row is missing is left out — and logged.** Leaving it out is right, but it
  is also the only way to lose the whole catalogue in silence, which is the state every image wallpaper
  imported by `download_wallpapers_themes.py` was in: that script records `document.id` and never the
  file behind it. `scripts/seed_wallpapers.py` is the one that mirrors bodies and thumbnails.

### messages.setChatWallPaper

Four intentions in one method, and telling them apart is the whole of it.

* **`id` without `wallpaper` is the other user accepting the invitation**, and the wallpaper has to be
  read out of the service message that `id` names — clients send no wallpaper at all here (Android
  `ChatThemeController.setWallpaperToPeer`, tdlib `SetChatWallPaperQuery` with `ID_MASK`). This used to
  resolve to "no wallpaper" and so **removed** the wallpaper it was asked to apply. The emitted action
  carries `same`, which is what makes clients draw an acknowledgment instead of a second invitation.
* **`inputWallPaperNoFile{id = 0}` plus `settings.emoticon` is a channel wallpaper**, not a removal:
  it names no catalogue row and carries its whole identity in the settings
  (`ChannelColorActivity`). Reading the zero id as "no wallpaper", as `ResolveWallPaperIdAsync` used to,
  cleared the wallpaper the admin was setting. Removal is the *absence* of `wallpaper`.
* **`revert` is a one-sided undo and announces nothing to the chat.** The rule used to be exactly
  inverted — `shouldSendServiceMessage = obj.Revert || obj.Id.HasValue` stayed silent on the manual
  change and spoke on the revert. It restores `PreviousWallpaperId`/`PreviousSettings`, which the
  `for_both` write leaves behind on the other side.
* **The response carries the `updatePeerWallpaper`, not a fabricated service message.** Android applies
  the wallpaper straight from it (`ChatThemeController.processUpdate` writes `userFull.wallpaper` /
  `chatFull.wallpaper` and persists it), so the calling session sees the change immediately while the
  service message arrives by push with a real message id. The push excludes `PermAuthKeyId`, not
  `AuthKeyId`: with PFS the request arrives on a temporary key.
* **Boost gates**: a `getChatThemes` fill wallpaper needs `channel_wallpaper_level_min` /
  `group_wallpaper_level_min` (9), anything else needs `channel_custom_wallpaper_level_min` /
  `group_custom_wallpaper_level_min` (10), through the existing `IBoostLevelCalculator`. `for_both` is
  meaningless for a channel and is **ignored** rather than refused — no error is documented for it.

`account.getChatThemes` serves "the full list of channel/supergroup wallpapers", so each theme's fill
wallpaper carries the theme's `emoticon` in its settings — without it a client cannot recognise the
wallpaper as a channel one. Its hash *is* the server's to define (Android stores `resp.hash` verbatim),
but it still has to survive a restart: `VectorHashHelper.ComputeNonZeroHash` plus FNV-1a over the text,
and the fallback themes derive their `Id`/`AccessHash` from the emoticon instead of `Random.Shared`.

```bash
# 1. mirror the catalogue from real Telegram (bodies + thumbnails + flags + settings)
TG_API_ID=... TG_API_HASH=... TG_SESSION=/root/sticker_seeder \
  python3 scripts/seed_wallpapers.py --download
# 2. import; upserts, so a user's own uploads survive a re-seed (--dry-run supported)
MONGO_URL=mongodb://172.23.0.8:27017 MINIO_ENDPOINT=172.23.0.10:9000 \
MINIO_ACCESS_KEY=... MINIO_SECRET_KEY=... \
  python3 scripts/seed_wallpapers.py --import
```

Probing it needs a throwaway Telethon script (temp dir, not `scripts/`); copy the connection and RSA
registration block out of `scripts/verify_stickers.py`. All of the following was measured once against this
deployment: `getWallPapers` re-quoted with its own hash answers `wallPapersNotModified`; a port of
Android's `calcHash` over the returned ids equals that hash; every document carries a non-empty
`file_reference`, a slug and a thumbnail, and `upload.getFile` serves the body;
`saveWallPaper(unsave=true)` on a **listed** wallpaper survives a second `getWallPapers` and
`resetWallPapers` brings it back with the original hash; `getMultiWallPapers` keeps the request order and
answers `WALLPAPER_INVALID` for an unknown entry; `installWallPaper(inputWallPaperNoFile{id=0})` is
`WALLPAPER_INVALID`; and `uploadWallPaper` of a real JPEG comes back with a real `document` (id, thumbnail,
`creator`), lands first in the caller's list and is found by its slug. Note that
`resetWallPapers` does **not** restore a wallpaper the account uploaded itself — that one is not part of
the default list.

See https://corefork.telegram.org/api/wallpapers

---

## Themes

Cloud themes (`ICloudThemeService` / `CloudThemeService`, `ThemeSettingsSerializer`, `ThemeFormatHelper`) and chat themes (`IChatThemeService` / `ChatThemeService`) live under `MyTelegram.Messenger/Services/Themes/`. All 10 theme RPCs are user-only (`BotMethodPolicy` answers bots `400 BOT_METHOD_INVALID`).

* **Storage collections:**
  * `themes` — canonical cloud theme documents (`ThemeId`, `AccessHash`, `Slug`, `Title`, `CreatorUserId`, `Default`, `Listed`, `ForChat`, `Documents` map keyed by format, `Settings`, `InstallsCount`).
  * `user_themes` — per-user saved/created list (`_id = "{userId}:{themeId}"`, monotonic `Order`, `Unsaved` tombstone so unsaving a default/listed theme hides it on subsequent `account.getThemes`). `account.getThemes` never leaks other users' custom themes.
  * `user_installed_themes` — per-user light/dark slots (`_id = "{userId}:{light|dark}"`), tracking either a cloud theme or a built-in `base_theme` (`theme = null`); `themes.InstallsCount` counts distinct installed users.
  * `theme_uploads` — metadata (`Format`, `MimeType`, `FileName`, `Thumbs`) recorded by `account.uploadTheme`.
  * `chat_themes` — built-in emoji chat themes (fallback 10 themes when empty).
  * `user_chat_themes` — active chat themes per private chat (stored symmetrically for both participants + `PeerType.Self` for Saved Messages) and per channel/supergroup. Never writes to `eventflow-dialogreadmodel`.
* **Uploads and thumbnails (`account.uploadTheme`):** Saves the file via `IMediaHelper.SaveMediaAsync` (no direct writes to `eventflow-documentreadmodel`). Because closed `file-server` skips `TInputMediaUploadedDocument.Thumb` for `application/x-tgtheme-*` MIME types, `UploadThemeHandler` persists the optional preview image directly via `IStoredFileStorage.UploadFileAsync(document.Id, tempPath, thumbSizeType: "m")` (reading dimensions via ImageSharp) so `upload.getFile` serves the `m` thumbnail.
* **Per-session access hashes:** `TDocument`, `TTheme`, and `TWallPaper` implement `IHasAccessHash`, so MyTelegram rewrites their `AccessHash` per session. All input checks (`TInputDocument`, `TInputTheme`, `TInputWallPaper`) validate via `IAccessHashHelper2.IsAccessHashValidAsync`.
* **Multi-client quirks:**
  * `tdesktop` pre-validates slug/title via `account.createTheme(..., document=inputDocumentEmpty)`; `CreateThemeAsync` validates title/slug/uniqueness first (`THEME_TITLE_INVALID`, `THEME_SLUG_INVALID`, `THEME_SLUG_OCCUPIED`) before rejecting empty document + empty settings with `THEME_FILE_INVALID`.
  * Multi-format documents (`android`, `ios`, `macos`, `tdesktop`, `android_x`, `unigram`, etc.) coexist on one theme; `account.updateTheme` updates only the target format entry and pushes `updateTheme` (with `creator = false` and each recipient's installed format) to installed users + creator's other devices.
  * `account.getUniqueGiftChatThemes` queries `unique-star-gifts` directly (batch-loading `star-gifts` for inherited `ThemeAvailable`/`ThemeSettings` with backdrop fallback), paginates via `offset`/`limit`/`next_offset`, resolves `users`/`chats` including `theme_peer`, and never returns `chatThemesNotModified` on an empty list (`hash = 0`, which TDLib treats as a 500 error).
* **Chat themes (`messages.setChatTheme`):** Emits `messageActionSetChatTheme` with `MessageActionType.SetChatTheme` and returns `null!` so `MessageDomainEventHandler` answers the RPC directly with the real `Updates` (`updateNewMessage`/`updateNewChannelMessage` + enriched `users`/`chats`) without duplicate self-pushes. Collectible gift themes are private-chat only (channels reject with `THEME_INVALID`), exclusive to one chat at a time (moving clears the previous chat for both sides and updates `unique-star-gifts.ThemePeer*`), and automatically cleared when the collectible is transferred, resold, or burned (`StarGiftCollectibleService` → `IChatThemeService.ClearGiftThemeForGiftAsync`). Note: `LayerN/Messages/RequestSetChatTheme` (`#e63be13f`) is implemented in messenger, though the closed vendor `session-server` currently only routes Layer 214+ `#81202c9`.

See https://corefork.telegram.org/api/themes

---

## BotFather

The management Mini App runs on the HTTPS host in `App__BotFatherDomain` with the
`App__BotFatherFrameOrigins` allowlist. The seeder installs the dedicated signing key in
`botfather-mini-app`. MyPortal validates launch data and the command server checks ownership.
Media uploads are staged in Redis for ten minutes. On save, photos use the photo aggregate
and GIFs go through FFmpeg and the existing animation publisher. OIDC and Serverless remain TODO.

`BotFatherBotService` (+ `.WebApps.cs`, `.Settings.cs`) answers @BotFather in-process; texts, keyboards and entities were
measured against real BotFather with Telethon on 2026-11-02. Only commands the server can carry out are
offered; Payments has no button (no "soon" stubs).

- **Where each field lives** (BotFather bots are read-model-only, see the memory note): name →
  `botfather-bot-state.Name` + user `FirstName`; about → user `About`; description and privacy policy →
  `bot_info` (`LangCode ""`); commands → `bot_commands` default scope; menu button → `bot_menu_buttons`
  (`UserId: null`). These are the documents `bots.set*` write and `users.getFullUser` reads. Every bot-info
  change bumps `BotInfoVersion` so clients drop their cached `botInfo`, and drops the cached user read model.
- **Inline mode needs `user.bot_inline_placeholder`**: clients never send an inline query to a bot without
  one. `/setinline` stores it on the user read model (`BotInlinePlaceholder`) and sets
  `botfather-bot-state.InlineEnabled`, which `getInlineBotResults` checks.
- **`user.bot_nochats`** (`/setjoingroups`, "Allow Groups?") is `BotNochats` on the user read model; BotFather
  itself is always nochats. `addChatUser`/`inviteToChannel` refuse such bots in groups with
  `BOT_GROUPS_BLOCKED`, `createChat` leaves them out.
- **Editing a menu in place**: `getBotCallbackAnswer` carries the message id from the *user's* box. BotFather's
  own copy has a different id, found as the user copy's `SenderMessageId`; the edit command also needs a
  non-zero `ReqMsgId` (0 is dropped as a repeat of the message's creation) and the encrypted bodies when message encryption is on.
- **Botpic** (`/setuserpic`) points the bot's `ProfilePhotoId` at the photo the owner sent (a message photo is
  a stored photo already). **Description picture** (`/setdescriptionpic`) is the sent `messageMedia` bytes in
  `bot_info.DescriptionMedia`: a 640x360 photo or a 320x180/640x360/960x540 animation.
- **Group privacy** (`/setprivacy`) is `BotPrivacyMode` on the user read model, served as `bot_chat_history`
  (its negation). New bots get it on, as on prod; bots made before it existed have it off. `BotGroupPrivacyFilter`
  drops such bots from the push of a group message (`excludeUserIds`) and from their `getChannelDifference`
  unless the message starts with `/`, mentions or replies to the bot, is a service message, or the bot is admin.
- **Default admin rights** live in `bot_default_admin_rights` (`Type` group/broadcast) via `BotDefaultAdminRights`,
  shared with `bots.set*DefaultAdminRights`; `getFullUser` serves `bot_group_admin_rights`/`bot_broadcast_admin_rights`.
- **Domain** (`/setdomain`) is `botfather-bot-state.Domain`. Bots' `inputKeyboardButtonUrlAuth` is converted to
  `keyboardButtonUrlAuth` on send/edit (`UrlAuthService`, side data in `bot-url-auth-buttons`);
  `requestUrlAuth`/`acceptUrlAuth` answer only for a button whose URL host is that domain (or a subdomain) and sign
  the URL like the legacy Login Widget: `hash = hex(HMAC-SHA256(sorted key=value lines, SHA256(bot token)))`.
  Bare links (`url` only) get `urlAuthResultDefault`: the server advertises no `url_auth_domains`.
- **Transfer ownership** asks for a recipient (username or shared contact) who has a dialog with the bot and a
  free bot slot, then a `requires_password` button; `getBotCallbackAnswer` checks the SRP password first
  (`PASSWORD_MISSING`, `PASSWORD_TOO_FRESH_%d` within 7 days of setting it, `PASSWORD_HASH_INVALID`).
- **Paid broadcast**: `BotBroadcastLimiter` holds every bot to 30 messages per second (Redis window per bot,
  `FLOOD_WAIT_1` past it) in sendMessage/sendMedia/sendMultiMedia/forwardMessages. With
  `botfather-bot-state.PaidBroadcast` and `allow_paid_floodskip` the cap is 1000/s and each message over 30 costs
  0.1 Star; the ledger keeps whole Stars, so a Star is debited per ten (`floodskip_number` on the row, the remainder
  in `bot-broadcast-billed:{bot}`), `BALANCE_TOO_LOW` when it cannot be paid. Enabling needs MAU ≥ 10000 (what prod's
  screen showed; MAU = distinct senders to the bot in 30 days, also stored as `BotActiveUsers`) and ≥ 100000 Stars
  (Bot FAQ).
- **Bots have no phone**: `user.phone` is never set for a bot (`UserMapper`); new bots get `PhoneNumber ""`
  (old ones `"0"`, which clients showed as `+0`).
- **`/deletebot`** (`DoDeleteBotAsync`) drops the token, every username pointing at the bot, `bot-owners`,
  `bot_info`/`bot_commands`/`bot_menu_buttons`/default rights/preview media/apps, disconnects business accounts,
  and wipes the profile like `UserDeletedEvent` with `IsDeleted = true`. `Bot` and `AccessHash` stay in the
  read model; `UserConverterService.ToDeletedUser` serves it as prod does any deleted account,
  `user{deleted, id, access_hash}` without bot flags, so clients show *Deleted Account*. Messages are kept.
  Search skips `IsDeleted` users. Every session of the bot is ended through
  `IAccountDeletionService.RevokeAllSessionsAsync`: devices as usual, plus the auth keys bound to the bot in
  `eventflow-authkeyreadmodel` without a device (`importBotAuthorization` registers none), each via
  `UnRegisterAuthKeyEvent`. The session server then logs one harmless `[ERR] ... AuthKeyUnRegisteredEvent:
  AUTH_KEY_UNREGISTERED` per key.
- **Sending to any deleted account** (bot or user) is `400 INPUT_USER_DEACTIVATED`:
  `IMessageAppService.CheckRecipientNotDeletedAsync`, called early by sendMessage/sendMedia/sendMultiMedia/
  forwardMessages and again inside `SendMessageAsync` for every other send path. System users are exempt.
- `/cancel` names the flow (`The command setname has been cancelled...`); any other unknown command answers
  `Unrecognized command. Say what?`, plain text without a flow answers with the help text.
- The seeder writes BotFather's own description and "/" menu (`UpdateBotFatherProfileAsync`). Its about text
  goes through `UpdateAboutCommand`, so installs whose BotFather predates the seeder (no aggregate) keep the
  old one.

## Telegram Business

Spec: https://corefork.telegram.org/api/business, https://corefork.telegram.org/api/bots/connected-business-bots. Client
reference: tdlib `QuickReplyManager.cpp`, `BusinessConnectionManager.cpp`, `BusinessWorkHours.cpp`.

### Quick reply shortcuts
- Shortcut list: `QuickReplyListAggregate` (one per user, `quickreplies_{userId}`); every event carries the whole
  resulting list. Shortcut ids come from `counters` (`quick_reply_shortcut_{userId}`).
- Messages are ordinary `MessageAggregate`s under `MessageId.Create(owner, id, quickReplyMessage: true)` with
  `MessageItem.QuickReplyItem` set. Ids come from the owner's normal message counter, so they never collide.
  They take **no pts**, touch no dialog (saga, `DialogReadModelLocator`, `PtsEventHandler`) and every owner-scoped
  history query filters `!IsQuickReplyMessage`. A new owner query must do the same.
- A shortcut is created by sending with `quick_reply_shortcut` to `inputPeerSelf` (`QuickReplyService.ResolveForSendAsync`).
  tdlib only accepts `updates` with one `updateMessageID` per random_id, `updateQuickReplyMessage` per message and
  exactly one `updateNewQuickReply` when created (`MessageDomainEventHandler.HandleSendQuickReplyMessageAsync`).
- Hashes are tdlib's: `getQuickReplies` = vector hash of (shortcut id, md5-hash of name, first message id, its
  edit_date) per listed shortcut; `getQuickReplyMessages` = (id, edit_date) ascending. A shortcut without messages
  is not listed (tdlib drops `count == 0`).
- `sendQuickReplyMessages` copies the stored messages (`QuickReplyService.BuildSendInputs`) into one send saga.

### Profile settings
- Work hours, location, greeting, away and intro are `UserAggregate` events stored in `UserReadModel` as
  `Business*Settings` records. The old handlers wrote TL objects into `eventflow-userreadmodel` under
  `BusinessWorkHours` etc.; `BusinessProfileLegacyMigrator` (command server, on start) republishes those as commands.
- `open_now` is computed per request (`BusinessProfileService.IsOpen`, Monday-based week minutes). Intervals are
  normalised with tdlib's `sanitize_work_hours` port. Greeting/away settings are returned to the owner only.
- `user.bot_business` stays a raw read-model field: BotFather bots have no aggregate.

### Greeting and away messages
`BusinessAutoReplyTrigger` (query server) → `BusinessIncomingMessageEvent` → `BusinessAutoReplyService` (command
server). Greeting: first message or silence ≥ `no_activity_days`. Away: per schedule, `offline_only` = not online for
10 minutes, once per chat per away period. Claims in `business_auto_replies`; sent messages carry
`MessageItem.IsBusinessAutoReply`, which never triggers another account's automatic replies.

### Connected bots
- `BusinessConnectionStore` over `connected_business_bots`; one bot per account; a new `connection_id` on every change,
  as the docs describe. Every change and disconnect reaches the bot as `updateBotBusinessConnect`.
- `invokeWithBusinessConnection` allows only the documented methods (`BusinessConnectionRightsMap`), checks rights,
  recipients/paused chats and the 24 h "can reply" window, and runs the inner request inside `BusinessConnectionScope`,
  so its `RequestInfo.BusinessBotId` is set. Sent messages get `via_business_bot_id`; the bot is answered with
  `updates` made of `updateBotNewBusinessMessage` (tdlib rejects anything else).
- `BusinessBotFeedHandler` feeds the bot incoming/outgoing messages, edits and deletions of its chats.
- All bot qts updates go through `IBotUpdatesSender`. qts comes from the shared Mongo counter `bot-qts-counters`
  (`IBotQtsCounter`), also reported by `getState`/`getDifference`: per-process counters handed out overlapping values
  and clients dropped the second update as a duplicate. Updates are stored as `UpdatesType.BotQtsUpdates` for
  `getDifference`, but only those produced in the query server reach the read model (`UpdatesAggregate` events are not
  persisted and the command server keeps only anti-spam rows); `updateBotBusinessConnect` from the command server is
  live-only, and tdlib recovers it with `account.getBotBusinessConnection`.
- Telethon probes: connect on port 20543 with `receive_updates` left on (the session-server rejects
  `invokeWithoutUpdates` around `initConnection`).

## Account deletion

`account.deleteAccount` → `IAccountDeletionService.DeleteAccountAsync`: emits `UserDeletedEvent`
(profile wiped, `IsDeleted = true` — `UserConverterService` turns that into `user.deleted`), releases
every username through `DeleteUserNameCommand`, revokes every device plus `SessionRevokedEvent`,
and drops the 2FA password. **Messages are not deleted** — the official server keeps the other
party's copy too, see the Telegram FAQ.

Before publishing the deletion command, reserve the normalized phone in `registration_cooldowns`.
The key is an HMAC derived from `App:AccessHashSecretKey`. Rotating this secret invalidates existing
reservations. Only an expiry is stored alongside the key. `auth.signUp` and `account.changePhone`
return `420 FLOOD_WAIT_X` until the later of these deadlines (zero disables the corresponding rule).

- `App__AccountDeletion__ReRegistrationDelayDays` after deletion (default 3, maximum 365).
- `App__AccountDeletion__SpamDelayDays` after the latest confirmed native anti-spam message deletion
  known when reserving the number (default 7, maximum 30 due to job retention). Reports alone do not count.

Scheduling or cancelling a pending deletion does not reserve the number. A failed deletion command can
leave a reservation until expiry. Existing account sign-in is unaffected.

With a 2FA password that was *not* passed to the method, deletion is delayed by
`App__AccountDeletion__TwoFaDelayDays` (7) when the password is older than a week **and** the account
was online in the last week (`user_status.LastOnline`); otherwise the account goes immediately. The
delayed case parks a record in `account_deletions`, pushes an `updateServiceNotification` with a
`t.me/confirmphone?phone=…&hash=…` link and answers `420 2FA_CONFIRM_WAIT_%d`.
Cancelling: `account.sendConfirmPhoneCode(hash)` → SMS code → `account.confirmPhone` (drops the
record and logs out the session that requested the deletion).

`AccountDeletionBackgroundService` (command server) executes due records and self-destructs accounts
idle longer than their `account.setAccountTTL` period.

**Never deleted:** system users (`PeerKindHelper.IsSystemUserId` — notification 777000, support 569999,
anonymous, group-anonymous, replies), anything with `Support = true`, bots, and the account configured
in `App__SupportUserId`. The check lives in `IAccountDeletionService.IsProtectedFromDeletion`, so it
covers the RPC (`403 USER_RESTRICTED`), the delayed-deletion sweeper and the TTL self-destruct alike.
See https://corefork.telegram.org/api/account-deletion

---

## Third-party bot verification

Official third-party services hand out an extra verification badge to users and chats. Telegram grants
that right out of band, and so does this server: **there is no API that turns a bot into a verifier** —
seed `bot-verifier-settings` yourself. `Icon` must be the `DocumentId` of a custom emoji that exists in
`eventflow-documentreadmodel`, otherwise clients draw nothing.

```bash
docker compose -p mytelegram exec -T mongodb mongosh tg --quiet --eval '
db["bot-verifier-settings"].updateOne(
  { BotId: NumberLong("2020001") },
  { $set: { Icon: NumberLong("5350513349223189212"), Company: "Acme Inc.",
            CustomDescription: "", CanModifyCustomDescription: true } },
  { upsert: true })'
```

Everything else is `Services/Bots/BotVerificationStore.cs` + `BotVerificationCache.cs`:

* The badge shows up in the official client only through `userFull.bot_info.verifier_settings` — that
  flag is what `ChatEditActivity` gates the whole "Verify Accounts" screen on, so the owner has to open
  the **bot's** profile, not their own.
* `bots.setCustomVerification` may be called by the bot itself (`bot` unset) or by its owner (`bot` set).
  A bot with no verifier settings, or with `Icon = 0`, gets `403 BOT_VERIFIER_FORBIDDEN`.
* Only users and channels can be verified — `chat`/`chatFull` have no `bot_verification` field, so a
  legacy group is `400 PEER_ID_INVALID`. Only the bot that issued a badge can revoke it.
* Description precedence: the bot's `custom_description` (only when `CanModifyCustomDescription`, max
  `bot_verification_description_length_limit` = 70 UTF-8 bytes, else `400 DESCRIPTION_TOO_LONG`), then
  the organisation's `CustomDescription`, then `Was verified by organization "X"`.
* The method answers `Bool`, so it also pushes `updateUser` / `updateChannel` — clients decide between
  "verify" and "remove verification" from the cached `bot_verification_icon`.
* `user.bot_verification_icon` in lists comes from the in-process `IBotVerificationCache`
  (30 s refresh); `users.getFullUser`, `channels.getFullChannel` and `messages.checkChatInvite` read the
  collection directly and are never stale.

See https://corefork.telegram.org/api/bots/verification

---

## Telegram Passport

The server is a **blind relay**: every document is encrypted client-side with a `passport_secret` that
is itself encrypted with the 2FA password, so nothing here can be decrypted. Services live in
`Services/Passport/`.

* **Passport secret** — `account.getPassword` must return
  `securePasswordKdfAlgoPBKDF2HMACSHA512iter100000` in `new_secure_algo` (an `Unknown` algo makes every
  official client abort with "update your app"). The encrypted secret arrives through
  `account.updatePasswordSettings.new_secure_settings`, is kept on `user-password`
  (`SecureAlgoSalt`/`SecureSecret`/`SecureSecretId`) and is handed back by
  `account.getPasswordSettings`. Removing the password destroys all Passport data.
* **`secureValue.hash`** is defined by the *server*: clients read it from the response and quote it
  verbatim in `account.acceptAuthorization.value_hashes` and in `secureValueError.hash`. Plain
  phone/email hash the plaintext (matching tdlib's `calc_value_hash`); everything else hashes the
  `(data_hash, secret)` pairs. `PassportValueStore.ComputeValueHash`.
* **Files** — uploaded with `upload.saveFilePart`, snapshotted out of `file_parts` into
  `passport_file_parts` by `PassportFileStore` (a client reusing its file id must not rewrite a stored
  document), downloaded through `upload.getFile` + `inputSecureFileLocation`. The gate on download is
  the session-derived access hash, **not** ownership — the bot reads the same blob.
* **Bot public key** — BotFather `/setpublickey` (`PassportPublicKey` on `botfather-bot-state`).
  `account.getAuthorizationForm` / `acceptAuthorization` answer `PUBLIC_KEY_REQUIRED` when the bot has
  no key or the quoted one does not match.
* **Scope** — `PassportScopeParser` turns the `UriPassportScope` JSON (`pd`/`pp`/`dl`/… plus the `idd`
  and `add` group aliases and the `s`/`t`/`n` flags) into `SecureRequiredType`.
* **Submission** — `acceptAuthorization` sends one service message to the bot. `MessageServiceMapper`
  renders it as `messageActionSecureValuesSentMe` for the bot and as `messageActionSecureValuesSent`
  (types only) for the sender's own copy.
* **`help.getPassportConfig`** — `Resources/passport-countries-langs.json`, overridable through
  `App__Passport__CountriesLangsFile`. It is served as **compact** JSON: tdlib looks a country up by
  searching the raw string for `"CC":"`, so a space after the colon makes every lookup miss.

See https://corefork.telegram.org/api/passport and
https://corefork.telegram.org/passport/encryption

---

## Telegram Stars

Spec: https://corefork.telegram.org/api/stars. Ledgers:
- Users **and bots**: `star-balances` / `star-transactions` (Stars), `ton-balances` / `ton-transactions` (nanograms). A bot's Stars are its own user wallet, never the channel ledger.
- Channels: `channel-revenue-balances` / `channel-revenue-transactions` (currency `stars`/`ton`). Paid media, paid messages, paid reactions, subscriptions and suggested posts credit here.

Rules:
- Read history only through `StarsLedgerQuery` (getStarsStatus/getStarsTransactions/ByID, revenue stats): it resolves self / owned bot (`bot-owners`) / channel admin (`CHAT_ADMIN_REQUIRED`) and pages by the `"{date}:{s|o}{_id}"` offset. Transaction ids are random GUIDs, so never page by id alone.
- `TransactionId` is shared: both legs of one payment carry the same id (the bot's `charge_id`), and a refund row reuses the charge id with `Refund=true` (`inputStarsTransaction.refund`). `_id` stays unique.
- Debit only with `StarsBalanceHelper.TryDebitAsync` / `DebitOrThrowAsync` (Ton equivalents), before any side effect; never "read balance, then `AddBalanceAsync(-x)`".
- Push `BalancePushHelper.PushStarsBalanceAsync` (updateStarsBalance) to every wallet whose balance changed; `sendStarsForm`/`sendPaymentForm` push the payer centrally.
- Non-peer counterparties use `StarsTransactionDocument.PeerKind` (`StarsTransactionPeerKind`: PremiumBot for Stripe top-ups, AppStore, PlayMarket, …). A money-bought Stars gift writes a row only for the recipient.
- Withdrawal needs Fragment, which is not connected: `getStarsRevenueWithdrawalUrl` validates owner, 2FA (no password → `PASSWORD_MISSING`, missing/wrong SRP → `PASSWORD_HASH_INVALID`), balance and `stars_revenue_withdrawal_min`, then answers `UNSUPPORTED` without moving funds; `withdrawal_enabled` is always false.
- `getStarsRevenueAdsAccountUrl` returns `MyTelegramMessengerServerOptions.Stars.AdsAccountUrl`; unset → `UNSUPPORTED`.
- Credit wallets only through `StarsBalanceHelper.AddBalanceAsync`, `TonBalanceHelper.AddBalanceAsync` or `ChannelRevenueHelper.CreditAsync`: they ensure the unique `WalletIndexes` (`UserId`; `PeerId`+`Currency`). Without them concurrent first credits upsert duplicate rows and split the balance (seen with 10 parallel paid reactions). Never key a wallet by `_id` such as `balance-{id}`.
- Optional `ReadOnlyMemory<byte>?` TL fields: write `: (ReadOnlyMemory<byte>?)null`; a bare `null` in `cond ? new ReadOnlyMemory<byte>(x) : null` becomes an empty value and sets the flag (every buyer saw an empty `bot_payload`).
- `inputInvoiceBusinessBotTransferStars` works only inside `invokeWithBusinessConnection` (`BusinessConnectionScope.CurrentBotId`) and requires the `transfer_stars` right. The recipient must be the connection's bot (`BOT_INVALID` otherwise). `payments.getStarsStatus` is user-only, so a bot sees its wallet through `getStarsTransactions` (bots calling getStarsStatus get `USER_REQUIRED` from the session server).
- Wrappers that run an inner query through `SubQueryExecutor` (`invokeWithBusinessConnection`, the attestation wrappers, `initConnection`, …) must derive from `BaseObjectHandler`: the inner handler already returns `rpc_result`, and an `RpcResultObjectHandler` wrapper sends `rpc_result` inside `rpc_result`. Errors still pass through, so only successful calls break.
- 2026-11-29: the 12 legacy `star-balances` documents `balance-{id}` (old giveaway and gift-code paths) were moved into the `UserId` wallets, one `migrated-balance-{id}` ledger row per user (`Giveaway Prize`, source channel).

### Star subscriptions

Spec: https://corefork.telegram.org/api/subscriptions. Collection `star-subscriptions` (`StarsSubscriptionService`):
- Ids: channel `{userId}-{channelId}` (one per channel); bot `{userId}-{botId}-{chargeId}` — every paid subscription invoice starts its own subscription.
- Bot subscriptions snapshot the original `InvoicePayload` bytes at checkout. On older subscriptions, both notifications and renewals look up the bot's original sale by charge and buyer (excluding refunds), then the bot's own invoice by slug. If neither exists, renewal stops before debiting the user and logs the missing payload.
- A user cancellation, reactivation or the first insufficient balance per billing period sends `updateBotStarsSubscription` via `BotUpdatesSender` (qts and offline difference). Exactly one flag is set: `canceled`, `restored` or `payment_failed`. Repeated requests, already claimed renewals and channel subscriptions do not trigger this update.
- `StarsSubscriptionRenewalService` (command-server, every minute): charges channel and bot subscriptions at `UntilDate`, retries for 3 days (`RenewalRetryWindow`), warns channel subscribers 3 days ahead (`ExpiringLeadTime`). A lapsed channel subscription (cancelled → at `UntilDate`, otherwise after the retry window) makes the subscriber leave the channel (not a ban; creator/admins stay).
- Bot renewal (`IBotInvoicePaymentService.RenewSubscriptionAsync`) sends the bot `messageActionPaymentSentMe{recurring_used, subscription_until_date}`; the first payment carries `recurring_init`.
- `missing_balance` / `subscriptions_missing_balance` / `STARS_SUBSCRIPTION_LOW_BALANCE` (appConfig + promoData) all come from `StarsSubscriptionService.GetShortfall`.
- Commands the server issues on its own (paid join, renewal, removal) use `StarsSubscriptionJoinUpdates.Detached(...)`: request commands are de-duplicated by `ReqMsgId`, so a constant `ReqMsgId = 0` makes the second join through one link a `DuplicateOperationException`; a detached request also keeps the import saga from answering the client's request a second time.
- `payments.botCancelStarsSubscription` is bot-only (`USER_BOT_REQUIRED`; tdlib `editUserStarSubscription` is `CHECK_IS_BOT()`), but `errors.json` lists it as `user_only`, and the closed session-server's compiled copy of that table answered bots `USER_REQUIRED` before dispatch, with no config switch. Likewise, `messages.toggleNoForwards#b2081a35` is in `UserOnlyHandlers` (intercepting bots with `USER_REQUIRED` instead of `BOT_METHOD_INVALID`), and the vendor session-server lacks the legacy Layer 135–222 constructor `messages.toggleNoForwards#b11eafa2` (rejecting it with `Not supported request`). The deployed session-server is `mytelegram-session-server-patched` (`build/docker/10.build-session-server-patched.sh`): `session-server/patch-user-only-handlers.py` patches those `RpcErrors..cctor` keys (`0x6dfa0622`, `0xb2081a35`) and normalizes `#b11eafa2` into `#b2081a35` (`Flags=0, RequestMsgId=null`) in-place inside `ProcessUnknownMessageAsync`, `ObjectSerializer<Canon>.Deserialize`, and `RequestToggleNoForwards.Deserialize`, pinned to the vendor binary's SHA-256 and exact offsets — a new vendor build fails the patch and has to be re-derived (`nm` on `MyTelegram.SessionServer.dbg`). Restarting session-server drops temp auth keys.
- A no-op bot cancel/restore is `SUBSCRIPTION_NOT_MODIFIED` (seen from Telegram for a repeated cancel, kurigram-org/kurigram#423; restore-when-live is by symmetry). User reactivation of a bot-cancelled subscription stays `PEER_ID_INVALID`: no source names another error for `changeStarsSubscription`.
- Subscription forms (`chatInvite.subscription_form_id`, `getPaymentForm` for a paid link or a bot subscription slug) are pinned in `stars-subscription-forms` (`StarsSubscriptionFormService`, TTL 1 day): `sendStarsForm` answers `FORM_EXPIRED` for an unknown/foreign/other-invoice form or one older than 10 minutes, and 406 `STARS_FORM_AMOUNT_MISMATCH` when the price changed. One-off bot invoices still accept any form id.
- E2E: lapse/renewal are simulated by moving `star-subscriptions.UntilDate`; the importer read model keeps the real period end.

### Paid media

Spec: https://corefork.telegram.org/api/paid-media and Bot API `sendPaidMedia`. Code: `Services/PaidMedia/` (`IPaidMediaService`, `PaidMediaHelper`, `PaidMediaPaymentForms`). Collections: `paid-media`, `paid-media-forwards`, `paid-media-forward-anchors`, `paid-media-payment-forms`.
- **Single path:** `SendMediaHandler`, `EditMessageHandler` (scheduled price edits), `GetExtendedMediaHandler`, `GetPaymentFormHandler`, `SendStarsFormHandler` and `SendPaymentFormHandler` all run through `IPaidMediaService`. `SendMultiMediaHandler`, `UploadMediaHandler` and `MediaHelper.CreateMediaPaidMedia` refuse `inputMediaPaidMedia`.
- **Limits and allowed items:** `stars_amount` is `1..appConfig.stars_paid_post_amount_max` (default `25000`); `extended_media` holds `1..10` photos or plain videos (no animated GIFs, stickers, audio, voice, round videos, or TTL; empty → `EXTENDED_MEDIA_EMPTY`). Regular users may only post in broadcast channels (`EXTENDED_MEDIA_PEER_INVALID` elsewhere); bots may send in private chats (including over business connections), groups, supergroups and broadcast channels, with an optional UTF-8 `payload` up to 128 bytes (`INVOICE_PAYLOAD_INVALID`).
- **Previews:** `messageExtendedMediaPreview.thumb` is always `photoStrippedSize` (never `photoPathSize`, which TDLib logs as an error and iOS/Desktop/tweb ignore); `video_duration` is always set (`>= 0`) for videos and `null` for photos.
- **Revenue routing and TDLib transaction shape:** Broadcast-channel posts credit `ChannelRevenueHelper` even when posted by a bot admin, and never emit `updateBotPurchasedPaidMedia`. Non-channel bot posts credit the bot's user wallet (splitting `star_referrals` affiliate commission when present), set `bot_payload` only on the bot's row, share `TransactionId` so `payments.refundStarsCharge` works, and deliver `updateBotPurchasedPaidMedia` via `IBotUpdatesSender` (unified `IBotQtsCounter` + `updates.getDifference`). **Leave `Title = null` on all paid-media `starsTransaction` rows**: a non-empty `title` makes TDLib's `StarManager` enter the `product_info` branch and drop channel paid-media sales as `Unsupported`.
- **Forms & concurrency:** `getPaymentForm` issues a 10-minute one-shot form (`FORM_ID_EMPTY`, `FORM_EXPIRED`, `FORM_SUBMIT_DUPLICATE`, `STARS_FORM_AMOUNT_MISMATCH`); checkout atomically claims the buyer slot in `paid-media` before debiting Stars (`MEDIA_ALREADY_PAID`, `BALANCE_TOO_LOW` with rollback). `PaidMediaDocument` is written before `SendMessageAsync` so immediate updates and channel admin pushes reveal without racing MongoDB.
- **Revealing & forwarding:** Senders, broadcast-channel creators/admins and buyers see revealed `messageExtendedMedia` (batched in `MessageConverterService.ToMessageList`, non-mutating). Forwarding with `drop_author = true` is rejected (`CHAT_FORWARDS_RESTRICTED`); non-channel bot forwards anchor to the canonical `PaidMediaDocument` via `paid-media-forward-anchors` → `paid-media-forwards`.

## Telegram Gifts

Spec: https://corefork.telegram.org/api/gifts and https://corefork.telegram.org/api/auctions .
Code: `Services/StarGifts/` (services) and thin handlers in `Handlers/LatestLayer/Payments/*StarGift*`.

* **One path per operation.** `StarGiftPurchaseService` (buy/deliver, `checkCanSendGift`, catalogue extras),
  `StarGiftCollectibleService` (upgrade, prepaid upgrade, drop details, transfer, resale, craft),
  `StarGiftOfferService`, `StarGiftAuctionService`, `StarGiftCollectionService`. `sendStarsForm` and
  `sendPaymentForm` both settle through them. `StarGiftAccessService` resolves `InputSavedStarGift`
  (user `msg_id` incl. `LocalMsgId`, chat `saved_id`, slug) and enforces owner / channel-admin
  (`post_messages`) rights.
* **TL builders.** `StarGiftTlBuilder` normalises every shared flag group of `starGift` (bits 0, 1, 4, 8,
  11): a group is claimed only when all its fields exist. `SavedStarGiftTlBuilder` builds pages with batched
  lookups. The owner always sees `from_id`/message (`name_hidden` only hides them from profile viewers);
  own collectibles carry `transfer_stars = 0` (tdlib treats the *flag* as "can transfer");
  `prepaid_upgrade_hash` is set only for other viewers of **unpaid** upgradable gifts. Android selects prepayment when present. Send `upgrade_stars` only when prepaid.
* **Anchors.** The stored gift is written *before* its message, with `MessageRandomId`. The query
  server's `MessageDomainEventHandler.AnchorGiftAsync` records the owner's copy in `MessageId` and the
  counterpart's in `SenderMessageId/SenderMessageOwnerId`, and marks the original
  `messageActionStarGift` `upgraded` + `upgrade_msg_id` when an upgrade message is anchored.
* **Editing gift bubbles.** `MessageAggregate.UpdateServiceMessageAction` →
  `MessageServiceActionUpdatedEvent` → read model + `ServiceMessageActionDomainEventHandler`
  (`updateEditMessage`, no `edit_date`). Used for saved/converted/upgraded/prepaid/offer state.
* **RPC results that must contain the new message.** tdlib requires exactly one new
  `messageActionStarGiftUnique{upgrade|craft}` in the result of upgrades and crafts. Those services send the
  message with the request's `req_msg_id` and return null, so the saga answers. For `sendStarsForm`,
  `StarGiftMessageService.ExpectPaymentResultAsync` stores a marker in `rpc-result-shapes` (TTL) and the
  query server wraps the saga reply in `payments.paymentResult`. A failed craft answers
  `updateStarGiftCraftFail` directly.
* **Forms.** Gift invoices get one-shot forms (`star-gift-payment-forms`, 10 min): `FORM_EXPIRED`,
  `FORM_SUBMIT_DUPLICATE`, `STARS_FORM_AMOUNT_MISMATCH`. The gift price includes `upgrade_stars` when
  `include_upgrade` (tdlib compares it).
* **Limits** mirror the AppConfig keys in `StarGiftLimits` (message length 128, convert window 7 days,
  6 pinned, 10 collections × 500 gifts, resale 125–100000 ⭐, commission 800‰ / TON 900‰).
  Per-user limits count purchases in `counters` (`star-gift-bought-{gift}-{user}`), not saved gifts.
* **Converted gifts are kept** with `Converted = true` (filtered out of lists) so the bubble can be
  re-rendered; a channel's gift converts into its revenue (`ChannelRevenueHelper`).
* **Auctions** (`star-gift-auctions`, `star-gift-auction-acquired`, `star-gift-auction-subscribers`) are
  driven by `AuctionRoundBackgroundService` (query server); rounds close under a version guard.
  `getStarGiftAuctionState` subscribes for 60 s and answers `NotModified` for an equal version.
* **Offers** reserve the amount at send time; `StarGiftOfferExpiryBackgroundService` (command server)
  declines expired ones with `messageActionStarGiftPurchaseOfferDeclined{expired}` and refunds.
* **Withdrawal and deposit.** The optional [testnet issuer](wallet-highload-testnet.md)
  automatically deploys a collection per GiftId. Direct withdrawal and single-use links require
  ownership, a temporary password and mature 2FA/session. A reserved withdrawal is settled by
  `GiftChainWorker`. A deposit returns a transfer BOC; credit requires a finalized matching transaction.
* Legacy data was migrated once (2026-12-06): 964 of 2607 saved gifts anchored to their message by
  owner/gift/date; unpaid upgradable gifts got a `prepaid_upgrade_hash`; collectibles got
  `CraftChancePermille = 250`.
* E2E: `/tmp/gifts/e2e.py`-style Telethon run against this server (send, hidden name, save/pin,
  collections+hash, upgrade-in-result, transfer cooldown, resale attributes/counters/commission, offers,
  craft, convert, prepaid upgrade, privacy) — 38/38 on 2026-12-06; auction rounds verified separately.

---

## Build & Deploy

> Only `docker compose` v2 is installed here (not `docker-compose`), and the stack is named
> **mytelegram** — always pass `-p mytelegram`, otherwise a duplicate `compose-*` stack comes up
> whose mongodb crash-loops on `DBPathInUse`.

```bash
# Tests
dotnet test source/MyTelegram.slnx

# A single service
cd build/docker && ./1.build-messenger-command-server.sh
docker compose -p mytelegram up -d messenger-command-server

# Everything
cd build/docker && ./build-all-amd64.sh
docker compose -p mytelegram up -d

# Logs
docker compose -p mytelegram logs -f messenger-command-server
docker compose -p mytelegram logs -f gateway-server | grep -i error

# Clean rebuild (the disk is nearly full — run docker builder prune -af first)
cd scripts && ./delete-bin-obj-folders.sh && cd ../build && ./build.sh
```

Scripts: `1.` command-server, `2.` query-server, `4.` sms-sender, `5.` gateway-server,
`6.` auth-server, `7.` data-seeder.

---

## Temporary auth keys (PFS)

Perfect Forward Secrecy means the client talks over a **temporary** auth key bound to its permanent
one with `auth.bindTempAuthKey`. Only permanent keys are persisted (`eventflow-authkeyreadmodel`,
which carries `Data`/`ServerSalt`/`AccessHashKeyId`); temp keys live in a `ConcurrentDictionary`
inside session-server and are swept by a `PeriodicTimer` once
`App__TempAuthKeyExpirationMinutes` have passed since the bind. They are in **no** durable store —
not the read model, not Redis — so a session-server restart also invalidates every one of them.

The server picks that lifetime itself and ignores the `expires_at` the client sent, so the setting
must not be shorter than the client's own temp-key lifetime. Android binds with
`expires_at = now + TEMP_AUTH_KEY_EXPIRE_TIME` = **24 h** (`tgnet/Defines.h`) and gives the key up
only when a request is answered with `-404`, so with the image default of 720 min a phone that
stays offline overnight returns with a key the server has forgotten. Hence
`App__TempAuthKeyExpirationMinutes=1500` (25 h) in `.env`.

The symptom is *partial* breakage rather than a dead client, which is what makes it confusing:
`ConnectionsManager::processServerResponse` re-handshakes on `-404` only when that datacenter is not
already handshaking, and only for the connection's own key kind
(`HandshakeTypeTemp` vs `HandshakeTypeMediaTemp`), so the connections that lose the race keep
re-sending on the dead key. Media downloads sit at "0 KB / 49.8 KB" forever while the rest of the UI
works, and session-server logs

```
[WRN] ConnectionId="…" authKeyId=6a68d3153cd692a (479225653360421162) authKey not found,
      sending auth key not found message to client
```

with **zero** `RequestGetFile` lines — the request dies at the auth-key check before dispatch, so
there is no `DOCUMENT_INVALID` and nothing at all in the file-server log to look at.

```bash
# is a failing key temp (absent) or perm (present)?
docker compose -p mytelegram exec -T mongodb mongosh tg --quiet --eval \
  'printjson(db["eventflow-authkeyreadmodel"].findOne({AuthKeyId: NumberLong("479225653360421162")}))'
# when was it last accepted, when did it start failing?
docker compose -p mytelegram logs -t --since 24h session-server | grep 6a68d3153cd692a
```

See https://corefork.telegram.org/api/pfs

---

## Debugging

| Symptom | What to check |
|---------|---------------|
| Handler is not invoked | `internal sealed class`, namespace `...LatestLayer.<Category>`, was the image rebuilt |
| Empty/wrong response | uninitialized `TVector`, the data in Mongo, `logs \| grep -i error` |
| Client crashes on the response | constructor ID match (`/schema-jppgr-am`), unset required fields |
| Android dies at startup with `ArrayIndexOutOfBoundsException: length=6; index=6` in `MediaDataController.processLoadedStickers` | `config.preload_featured_stickers` is set while a trending emoji list is non-empty; the flag must stay off, see Stickers above. The stack trace is the only evidence — the server logs a perfectly healthy `getFeaturedEmojiStickers` |
| Half the media never loads | `authKey not found` in session-server — an expired temp key, see PFS above |
| Media stops loading for everyone at once, logs show `FILE_REFERENCE_*` | a refresh source is handing out an empty or stale `file_reference`. Check it returns a non-empty one (see File references above); `App__FileReferences__Mode=LogOnly` turns the refusal back into a log line while you find the path |
| A draft shows up on one device only, or comes back after being cleared | no `updateDraftMessage` was pushed, or it was pushed without a `globalSeqNo`; check that the clear went through the dialog (`DraftClearedEvent`) and not around it, see Message drafts above |
| An archived chat is still in the main list, or the archive looks empty | `getDialogs` folder predicate: an absent `folder_id` and `0` both mean the main list, and a dialog that was never archived stores no `FolderId` — see Dialog folders above. A second device that never learns about the archiving is the missing `updateFolderPeers` push |
| Folder tabs revert their order, or folder tags turn themselves on | `eventflow-dialogfiltersettingsreadmodel` for that user: no `Order` means `updateDialogFiltersOrder` never reached the aggregate, and `TagsEnabled` is what `messages.dialogFilters.tags_enabled` must report — never a constant |
| Part of a screen is empty, logs are clean | diff the surface's methods against **real Telegram** (see Verify above); an empty list with `hash = 0` logs nothing but gets re-requested forever, so a handler called far more often than its refresh interval is the tell |
| The "@" strip suggests bots that answer nothing, or a bot dismissed from one strip vanishes from another | top peers: `botsInline` must be filtered by `botfather-bot-state.InlineEnabled`, and `resetTopPeerRating` must honour `obj.Category` — see Top peer rating above |
| `contacts.getTopPeers` is called on every search open and never answers `topPeersNotModified` | the hash, the category order, or an omitted empty category — all three make tdlib's and tdesktop's hash unmatchable, and none of them logs anything |
| Which connection is actually the user's | gateway `New client connected` by remote IP × `LocalPort`: `172.23.0.1` is the docker host (local scripts), an IP that only sends `req_pq_multi` and drops is a scanner — do not diagnose from their warnings |
| The wallpaper picker only offers gradients | every image and pattern row names a `DocumentId` with no document: `db.wallpapers.countDocuments({DocumentId:{$ne:NumberLong(0)}})` against `eventflow-documentreadmodel`. `WallPaperCatalog` now logs `leaving it out of the response` for each one. Fix by seeding with `scripts/seed_wallpapers.py`, not `download_wallpapers_themes.py` — see Wallpapers above |
| Removing a wallpaper from the list, or a whole reset, comes back on the next refresh | `user_wallpapers` for that user: an unsaved **preinstalled** wallpaper needs a `Removed: true` tombstone, because the list is rebuilt from the catalogue every call |
| `account.getWallPapers` is called on every screen open and never answers `wallPapersNotModified` | the hash: Android computes its own with `calcHash` over the ids **in the order served**, so it must be `WallPaperListHashHelper`, and the served order must be stable. Nothing logs this |
| An uploaded notification sound disappears after the tone list refreshes | `account.uploadRingtone` did not add it to `saved_ringtones`. Android, tdesktop and iOS never call `saveRingtone` after uploading and let the server's list overwrite their cache — see Notification sounds above. The upload itself logs a success |
| A notification sound cannot be selected for a chat, or reverts to the default | `account.updateNotifySettings` must store `settings.sound` (it passed `string.Empty`) **and** `peerNotifySettings` must report it in the field for the caller's platform: `android_sound` for Android, `ios_sound` for iOS, `other_sound` for desktop/macOS/web/tdlib. A hardcoded `notificationSoundDefault` in `DialogMapper` looks exactly like the user's choice not sticking |
| Muting a chat clears its notification sound, or choosing a sound unmutes it | `PeerNotifySettingsAggregate` must merge into the current settings: every `inputPeerNotifySettings` field is optional and clients send only what they change |
| A sound set for Saved Messages is stored and then read back as the default | `account.getNotifySettings` must resolve the peer through `IPeerHelper` like the write path does: `inputPeerSelf` is `PeerType.Self`, and reading it as `PeerType.User` addresses a different aggregate id |
| An OGG notification sound is never converted, `saveRingtone` always answers `savedRingtone` | the server running it has no MinIO credentials — the log carries `could not be stored` + `403 InvalidAccessKeyId` from `StoredFileStorage`. Both messenger services need `Minio__*`, see Notification sounds above |
| Setting a chat or channel wallpaper clears it instead | `messages.setChatWallPaper` resolution: `id` without `wallpaper` means "apply the one in that service message", and `inputWallPaperNoFile{id = 0}` with an emoticon is a channel wallpaper — see Wallpapers above. Both look like a successful call in the log |
| A method never answers at all and the client hangs | `logs \| grep "Unsupported request"` — a constructor with no schema class makes `HandlerHelper.TryGetHandler` throw inside the fire-and-forget `Task.Run` of `DefaultDataProcessor`, so nothing is sent back. Serve the second constructor through the `LayerN` triple, as `account.uploadWallPaper#e39a8f03` is |
| The transcribe spinner never stops | no `updateTranscribedAudio` reached the caller, or it carried a different `transcription_id` than the RPC did — tdlib matches on that id alone and Android never times the operation out, so the spinner outlives the app. Check `db.transcriptions.findOne()` for `Pending: true` with an expired `ClaimedUntil` (no worker: `TranscriptionBackgroundService` runs in command-server only) and see Voice message transcription above |
| Every transcription comes back empty | the recognition provider refused, or the body needed ffmpeg and it is missing. Both are logged by the worker (`Giving up on transcribing document …`). Test the endpoint with `curl` before reading any server code; on Deepgram a 403 means the project cannot use the configured `Model` |
| The translate button or the "Translate this chat?" bar does not exist at all on iOS, Unigram or Web | `help.getAppConfig` is missing `translations_manual_enabled` / `translations_auto_enabled`; those three clients read an absent key as `"disabled"`. Android works, which is what makes it look client-specific. Nothing logs it — see Message translation above |
| A translated message loses its bold/links, or the formatting lands on the wrong words | the entity round trip: `App__Translation__PreserveEntities`, or a caller who is not Premium (entities are Premium-only by design). Formatting on the *wrong* words is a UTF-16 offset bug — `translation_texts` holds the decoded result, so compare `Text.Substring(offset, length)` against what the entity claims |
| Translations stop working part-way through a month | the DeepL character quota. `curl -H "Authorization: DeepL-Auth-Key $KEY" https://api-free.deepl.com/v2/usage`; the caller sees `TRANSLATE_REQ_QUOTA_EXCEEDED`. An empty `translation_texts` while clients keep asking means the cache is not being written, which burns the quota several times over |
| "Translate this chat?" comes back after being dismissed, or only on one device | `peer_translations_disabled` for that user: `messages.togglePeerTranslations` must store it and all three full-info handlers must report it. `ChannelFullMapper` hardcoding `TranslationsDisabled = false` looks exactly like this |
| The channel autotranslation switch does nothing | `channel.autotranslation` was never emitted by `ChannelConverter`, or the write did not go through `ChannelAggregate` so no `updateChannel` was pushed. `db["eventflow-channelreadmodel"].findOne({ChannelId:…}).Autotranslation` is the tell |
| `transcriptions` rows fail with "does not accept … and ffmpeg is not installed" | the provider is `OpenAiCompatible`, which refuses OGG, on an image without ffmpeg. Either install it or switch `App__Transcription__Provider` back to `Deepgram`, which takes a voice note unchanged |
| Non-Premium users are never offered the transcribe button | `transcribe_audio_trial_weekly_number` is back at 0, or the table changed without `AppConfigHelper._hash` being bumped so clients never re-read it. tdesktop hides the trial UI entirely below 1 |
| The transcription trial counter jumps back, or a "0 left" toast appears for a Premium account | the two trial fields of `messages.transcribedAudio` share flag bit 1: emitting them for an unlimited caller reads as an exhausted quota, and emitting only one throws inside the serializer so the request is never answered |
| Telethon cannot talk to the server at all | it ships Telegram's public keys and cannot match the fingerprint in our `res_pq`, so the handshake dies at step 1 with `auth_key generation failed` while auth-server logs only `[Step1] ReqPqMultiHandler` retries. Register the server key: `docker cp <auth-server>:/app/private.pkcs8.key`, `openssl rsa -pubout \| openssl rsa -pubin -RSAPublicKey_out`, then `telethon.crypto.rsa.add_key(pem, old=False)` — see `scripts/verify_stickers.py` |
| Telethon connects, then hangs and drops | server→client msg_ids arriving ~743 days in the future, which Telethon discards (`Server sent a very new message`). **Check which host you are actually talking to** — this was traced to a *different* testgram deployment (`109.107.181.246`), not this one, where the skew is 0. A deployment shows it when its session-server carries the pre-fix `MessageIdHelper`, whose `last + 4` branch can never return to the clock; widen `MSG_TOO_NEW_DELTA`/`MSG_TOO_OLD_DELTA` in `telethon/network/mtprotostate.py` to probe such a host |
| Clicking an animated emoji animates nothing on the other device | the interaction is relayed but its `msg_id` belongs to the clicking user's own numbering — see Animated emojis above; both sides log a healthy `setTyping`/`updateUserTyping`, so the only evidence is the id itself |
| Calls do not work | `env \| grep WebRtc`, `systemctl status coturn`, `db.call_sessions.find().sort({Date:-1}).limit(5)` |

---

## WebRTC / Calls

`/etc/turnserver.conf`:
```conf
listening-port=3478
external-ip=YOUR_SERVER_IP
realm=testgram.local
user=testgram:testgram123
lt-cred-mech
fingerprint
log-file=/var/log/turnserver.log
```

`.env`:
```bash
App__WebRtcConnections__0__Ip=YOUR_SERVER_IP
App__WebRtcConnections__0__Port=3478
App__WebRtcConnections__0__Turn=True
App__WebRtcConnections__0__Stun=True
App__WebRtcConnections__0__UserName=testgram
App__WebRtcConnections__0__Password=testgram123
```

---

## Fragment / multiple usernames

See https://corefork.telegram.org/api/fragment. Users, bots and channels may have several usernames:
- **Basic** (`Editable=true`): changed with `account.updateUsername` / `channels.updateUsername`;
  users and channels can never disable it, a bot may while another username stays active.
- **Fragment collectible** (`Editable=false`): attached by the administrator (there is no Fragment
  marketplace here), starts **disabled** and is visible only to its owner until activated.

### Storage and edits
- `Usernames` (`List<UsernameInfo>`) in the user/channel read model is written **only** by
  `UserUsernamesChangedEvent` / `ChannelUsernamesChangedEvent` (aggregate methods `SetUsernames` /
  `SetChannelUsernames`), plus `UserNameUpdatedEvent` / `ChannelUserNameChangedEvent`, which replace
  the editable entry in place (empty name removes it, a new one goes first). Never `$set` it.
- `UsernameListEditor` (Domain.Shared) holds the rules, mirroring tdlib `Usernames.cpp`: the list is
  active usernames in display order, then disabled ones; enabling appends to the active ones,
  disabling moves to the front of the disabled ones; at most 10 active (`USERNAMES_ACTIVE_TOO_MUCH`);
  reorder must name every active username exactly once (`ORDER_INVALID`); `deactivateAll` keeps the
  editable entry. Handlers validate against the read model with it, then publish the whole new list.
- `UsernamesDomainEventHandler` (query server) pushes `updateUserName` (owner's other sessions get
  the full list, contacts only active entries; excludes `PermAuthKeyId`) or `updateChannel` + the
  `channelAdminLogEventActionChangeUsernames` entry.

### Wire shape
`UsernameVectorBuilder`: as soon as the visible list holds a collectible, `username` is **unset** and
`usernames` carries everything (first = main). tdlib logs an error and drops *all* usernames when both
are set. With only the basic username visible, it goes in `username` with no vector. The mapper
builds the owner's view; `UserConverterService` (non-self, not the bot's creator) and
`ChatConverterService` (non-creator) rebuild it without disabled collectibles.
`contacts.resolveUsername` treats a disabled collectible as not occupied for everyone but its owner.

### Catalogue and assignment
`fragment_collectibles` (configuration, not EventFlow; read through `IFragmentCollectibleCatalog`):

```javascript
{
  _id: "fragment-username-blockchain",
  type: "username",            // "username" | "phone" (phone = bare digits, 888...)
  username: "blockchain",
  purchase_date: 1712160000,   // unixtime; numbers may be Int32/Int64/Double
  currency: "USD", amount: 14500,                              // minor units
  crypto_currency: "TON", crypto_amount: NumberLong("50000000000"),
  url: "https://fragment.com/username/blockchain",
  // set by scripts/assign-nft-username.sh, consumed by the command server:
  owner_peer_type: "user",     // "user" | "channel"
  owner_peer_id: NumberLong("2010001"),
  assign_state: "applied"      // pending | applied | failed (+assign_error) | revoke_pending | revoked
}
```

- `scripts/init-fragment-nft.sh` upserts catalogue fields only (owners survive a re-run).
- `scripts/assign-nft-username.sh [--channel] [--revoke] <peer_id> <username>` marks the entry
  `pending` / `revoke_pending` and waits. `FragmentCollectibleAssignmentService` (command server,
  every 5 s) reserves the name via `CreateUserNameCommand` (fails if another peer holds it), sends
  `SetUsernames`, and marks the entry. On first start it also replays collectibles that the old
  script had written straight into read models (flag in `fragment_migrations`).
- A username listed in the catalogue that nobody holds makes `checkUsername` / `updateUsername`
  answer `USERNAME_PURCHASE_AVAILABLE`.
- Phone collectibles are catalogue entries only; nothing is created at sign-up. Logging in with an
  888 number uses the normal SMS code (real Telegram sends `auth.sentCodeTypeFragmentSms`, which
  needs a Fragment site this deployment does not have).

### Verified and fake badges
`scripts/set-peer-badge.sh [--off] user <id> verified` / `channel <id> fake` records a request in
`peer_badge_requests`; `PeerBadgeAssignmentService` (command server, every 5 s) turns it into
`SetVerifiedCommand` / `SetFakeCommand` and pushes `updateUser` / `updateChannel`. Both messenger
servers must know `ChannelFakeHasSetEvent`, so deploy them together.

### fragment.getCollectibleInfo
`Handlers/LatestLayer/Fragment/GetCollectibleInfoHandler.cs`. Answers only for collectibles the
caller can see: own (or own channel / owned bot), a username its holder activated, or a phone
number the holder's privacy shows to the caller (checked through `UserConverterService`).
Otherwise `COLLECTIBLE_NOT_FOUND`; empty input `COLLECTIBLE_INVALID`. The Android client calls it
from `FragmentUsernameBottomSheet` when a non-editable username or an 888 number is tapped.

---

## Suggested Posts

See https://corefork.telegram.org/api/suggested-posts.

### Direct-messages monoforum & topic isolation
- `channels.updatePaidMessagesPrice` (`UpdatePaidMessagesPriceHandler`) creates or reuses the linked monoforum (`IsMonoforum = true`, `LinkedMonoforumId = broadcastChannelId`), runs internal EventFlow commands with detached `ReqMsgId = 0`, broadcasts `ChannelCacheInvalidatedEvent` to drop stale caches across both messenger servers, and returns a single `TUpdates` carrying both `TChannel`s.
- Every monoforum topic is private between the topic owner (`SavedPeerId`) and broadcast channel admins with `ManageDirectMessages` (plus creator): `MonoforumAccessHelper` enforces topic write access, `MessageDomainEventHandler` and `SuggestedPostDomainEventHandler` push live updates strictly to `GetTopicAudienceUserIdsAsync`, and `GetHistoryHandler` / `GetMessagesHandler` / `GetChannelDifferenceHandler` filter non-admin reads by `SavedPeerId == selfUserId`.
- `MessageConverterService.ComputeChannelMessageOut` computes `out = true` for channel admins viewing channel-authored monoforum messages (`SendAs == broadcastChannel`) and `out = false` for the topic owner.

### Validation, approval, escrow, refunds & settlement
- `SuggestedPostHelper` centralizes all bounds matching `AppConfigHelper.g.cs` (`stars_suggested_post_amount_min/max`, `ton_suggested_post_amount_min/max`, `stars_suggested_post_future_min/max`, `stars_suggested_post_commission_permille = 850`, `stars_suggested_post_age_min = 86400`), strips client-supplied `accepted`/`rejected`, forbids combining `sendMessage.schedule_date` with `suggested_post`, and rejects unsupported media types across `SendMessage`, `SendMedia`, `SendMultiMedia`, `ForwardMessages`, and `SaveDraft`.
- `paid_suggested_post_stars` / `paid_suggested_post_ton` are set **only** on published/scheduled broadcast channel posts (`post = true`), never on monoforum suggestions.
- `ToggleSuggestedPostApprovalHandler` enforces directionality (sender cannot self-approve/decline; user suggestion requires `ManageDirectMessages` + `PostMessages` to approve and `ManageDirectMessages` to decline; channel counter-proposal is approved/declined only by the topic owner and published as an admin/creator), rejects `reject_comment > 128` chars or stale `schedule_date < now - 86400`, atomically claims the `suggested_post_settlements` document, debits the payer into escrow (with `title = "Suggested Post"`, `paid_messages = 1`, shared `TransactionId`, no premature channel credit; emits `balance_too_low` and stays pending if short), publishes or schedules to the broadcast channel, updates the original suggestion via `UpdateSuggestedPostCommand` (`MessageSuggestedPostUpdatedEvent` -> `SuggestedPostDomainEventHandler` pushes `updateEditChannelMessage`), and emits `messageActionSuggestedPostApproval`.
- `ScheduledMessageDispatcher` transitions scheduled paid posts from `scheduled` -> `published` on flush and sets `SettleAt = PublishedAt + age_min`.
- `SuggestedPostRefundHelper` refunds 100% gross on early delete of scheduled (`DeleteScheduledMessagesHandler`) or published (`DeleteMessagesHandler`) posts before settlement, using the original `TransactionId` with `refund = true`, `title = "Suggested Post"`, `paid_messages = 1`, and emitting `messageActionSuggestedPostRefund`.
- `SuggestedPostSettlementProcessor` (hosted by `SuggestedPostSettlementBackgroundService` on command-server) settles due `published` posts after `age_min`, verifies the broadcast post still exists (refunding if deleted), credits net proceeds + nanostars (`ChannelRevenueHelper` folds nanostars at `1_000_000_000` and sets `paid_messages = 1`, `title = "Suggested Post"`), pushes revenue status, and emits `messageActionSuggestedPostSuccess` with `from_id = broadcastChannel` and net price.
- `EditMessageHandler` blocks editing published/scheduled `paid_suggested_post_*` posts and finalized (`accepted`/`rejected`) suggestions; `SendScheduledMessagesHandler` blocks forcing early send of paid suggested posts.

---

## Fact-checks

See https://corefork.telegram.org/api/factcheck.

- **Eligibility & AppConfig:** authorized accounts live in `factcheckers` (`_id` / `UserId`, `Enabled`, `CanEditFactcheck`, `Country` ISO 3166-1 alpha-2, fallback `"US"`). Shared `AppConfigHelper` serves `can_edit_factcheck = false` and `factcheck_length_limit = 1024`; `GetAppConfigHandler` overrides `can_edit_factcheck = true` per account via `IFactCheckService` and folds a salt into the config hash so granting/revoking eligibility invalidates client caches.
- **Scope & validation:** all three methods (`messages.getFactCheck`, `messages.editFactCheck`, `messages.deleteFactCheck`) are user-only (`BOT_METHOD_INVALID` for bots) and verify `InputPeer` access hashes. Creating/editing/deleting is restricted to non-monoforum broadcast channels (`PEER_ID_INVALID` otherwise, `CHANNEL_PRIVATE` on private channels the checker has not joined) and eligible message types (rejecting service messages, scheduled/quick-reply/suggested posts, stickers, round video notes, polls, dice, geo, contacts, games, invoices, giveaways, paid media, stories, checklists). Text is non-empty (`MESSAGE_EMPTY`), measured in UTF-16 code units (`<= 1024`, `INPUT_TEXT_TOO_LONG`), validated via `MessageEntityValidator`, normalized via `MessageEntityNormalizer`, and filtered to `Bold`/`Italic`/`TextUrl`/`Url`.
- **Wire contract & forwarding:** `MessageConverterService` attaches min `TFactCheck(need_check = true, hash)` across batch `ToMessageList`, single `ToMessage(IMessageReadModel)`, and `ToMessage(MessageItem)` (preserving fact-checks across edits/comments and resolving forwarded channel posts via `FwdHeader.FromId` + `ChannelPost`, while omitting them for bots). `messages.getFactCheck` enforces read access and peer scoping, resolves direct and forwarded channel posts, and returns a **strict positional 1:1 `Vector<FactCheck>`** with empty `TFactCheck(hash = 0, need_check = false)` sentinels for missing/deleted entries (required by TDLib, iOS, tdesktop, Android, tweb, telegram-tt). `ComputeHash` includes `Country` and never returns `0`.
- **Routing, PTS & real-time updates:** `0x0589ee75` (`editFactCheck`) and `0xd1da940c` (`deleteFactCheck`) are registered in `ObjectIdConsts.CommandServerHandlers` and forwarded from QueryServer to CommandServer. `FactCheckUpdatePublisher` allocates monotonic channel PTS via `IIdGenerator`, persists durable `TUpdateEditChannelMessage` (`CreateUpdatesCommand` + `UpdatePtsCommand`) for `updates.getChannelDifference`, pushes live updates with full `TFactCheck(need_check = false)` (or `null` on delete) without touching `edit_date`, and propagates updates to the linked discussion group auto-forward when present. `deleteFactCheck` is idempotent when no fact-check exists. Deleting channel messages or channels removes orphaned `message_factchecks` rows.

---

## Contacts

See https://corefork.telegram.org/api/contacts.

- **Normalization & hashing (`ContactPhoneHelper`):** Phonebook normalization strips `+`, spaces, `-`, `(`, `)`, `.` (leaving `Extensions.ToPhoneNumber()` untouched for auth validation). `contacts.getContacts` hash matches TDLib/Android/iOS: unsigned `VectorHashHelper` over `[saved_count, ...sorted_active_contact_user_ids_up_to_100000]` without unconditionally injecting `self`. `saved_count` is the caller's `ImportedContactReadModel` row count.
- **Import, `popular_invites`, `retry_contacts` & sign-up linkage:** `contacts.importContacts` looks up users directly via `GetUsersByPhoneNumberListQuery` (MongoDB, not Redis-only), enforces `PrivacyType.AddedByPhone` (hidden registered users stay `userId = 0` and are excluded from `popular_invites`), caps per-call batches at `1000` with overflow `client_id`s in `retry_contacts`, persists `ImportedContactAggregate` (`SaveImportedContactCommand` with `Date`) + `ContactAggregate` (`CreateContactCommand`) synchronously on CommandServer, and returns full contact users (`Contact`, `MutualContact`, custom names, privacy). On new-user sign-up (`UserCreatedEvent` in CommandServer `UserDomainEventHandler`), matching `ImportedContactReadModel` entries are linked to the new account and send `messageActionContactSignUp` when `ShowContactSignUpNotification` is enabled.
- **Add, edit, accept & notes:** `contacts.addContact` validates `TInputUserFromMessage` via `IFromMessagePeerResolver`, preserves an existing contact's `Phone` when edited with `phone = ""` (without re-triggering `share_contact`), and supports LayerN `#e8f463d0`. `contacts.acceptContact` writes the accepter's phone onto the requester's `ContactAggregate` via `UpdateContactPhoneCommand`. `ContactNoteHelper` enforces the 128-rune limit, clears whitespace-only text, and filters formatting entities to TDLib's `is_allowed_quote_entity_type` allowlist (`Bold`, `Italic`, `Underline`, `Strike`, `Spoiler`, `CustomEmoji`, `FormattedDate`).
- **Delete, `deleteByPhones` & `resetSaved`:** `contacts.deleteContacts` validates every `IInputUser`, handles empty/non-contact/multi-user calls with one consolidated `TUpdates` (never hanging or sending duplicate RPC replies), clears `ShareContactPending` and `close_friends`. `contacts.deleteByPhones` runs synchronously, normalizes phones, deletes both `ImportedContactAggregate` (unregistered & registered) and `ContactAggregate` entries. `contacts.resetSaved` (`0x879537f1`, routed to CommandServer via `ObjectIdConsts` + `MessengerEventHandler`) deletes all `ImportedContactAggregate` entries for the caller (resetting `saved_count` to `0` while keeping registered Telegram `ContactReadModel` entries) and pushes `updateContactsReset` to other sessions.
- **Search & statuses:** `contacts.search` (LatestLayer `#11f812d8` and Layer 226+ `#05f58d0f` with `broadcasts`/`bots` flags) performs case-insensitive matching, puts contacts and joined channels in `my_results` and public non-contacts/unjoined public channels in `results` without duplicates, and preserves exact-phone-only non-contact lookup (`AddedByPhone`). `contacts.getStatuses` evaluates target privacy + self reciprocity in O(1) queries, excludes deleted/bot accounts, and returns `userStatusEmpty` when blocked by the contact.
- **Close friends, takeout & bot policy:** `UserConverterService` and `GetFullUserHandler` populate `TUser.CloseFriend` (only when `user.Contact == true`) and `TUser.StoriesHidden`. `GetContactUserIdListByTargetUserIdListQueryHandler` projects `SelfUserId` (story/contact owners who have the viewer in their contacts). All user-only `contacts.*` methods are blocked for bots in `BotMethodPolicy`; `build/docker/session-server/patch-user-only-handlers.py` removes those 23 `contacts.*` entries from vendor `session-server`'s `UserOnlyHandlers` so bots receive `400 BOT_METHOD_INVALID` instead of `400 USER_REQUIRED`, and exempts `invokeWithTakeout#aca9fd2e` in `SessionDataDispatcher.DispatchSessionDataAsync` so takeout calls (`contacts.getSaved`, `account.finishTakeoutSession`) forward to `messenger-query-server`'s `InvokeWithTakeoutHandler` instead of throwing `500 API NotImplemented`. New non-bot users default `ShowContactSignUpNotification = true`.

---

## Skills

| Skill | Purpose |
|-------|---------|
| `/schema-jppgr-am` | TL schema: find constructors, diff layers, decode hex |
| `/check-handler <path>` | Check a handler for common mistakes |
| `/test-handler <Name>` | Registration, logs, data in Mongo |
| `/rebuild-service <svc>` | Build the image + restart + startup logs |

---

## Resources

- API: https://corefork.telegram.org/api · Methods: https://corefork.telegram.org/methods · Schema: https://corefork.telegram.org/schema
- TDLib: https://github.com/tdlib/td · Android: https://github.com/DrKLO/Telegram · TDesktop: https://github.com/telegramdesktop/tdesktop
- Schema API: https://schema.jppgr.am
