# Testgram

[![API Layer](https://img.shields.io/badge/API_Layer-237-blueviolet)](https://corefork.telegram.org/methods)
[![Layer Transcoding](https://img.shields.io/badge/Client_Compatibility-Layers_2--237-informational)](source/src/MyTelegram.LayerTranscoding)
[![MTProto](https://img.shields.io/badge/MTProto_Protocol-2.0-green)](https://corefork.telegram.org/mtproto/)
[![.NET](https://img.shields.io/badge/.NET-10.0-512bd4)](https://dotnet.microsoft.com/)
[![Fork](https://img.shields.io/badge/fork-loyldg%2Fmytelegram-blue)](https://github.com/loyldg/mytelegram)
[![Testgram Channel](https://img.shields.io/badge/Subscribe-_Testgram_Channel-0088cc)](https://t.me/testgramrofl)
[![Testgram Discussion Group](https://img.shields.io/badge/Join_-Testgram_Discussion_Group-0088cc)](https://t.me/+etFTfnAPU7Q1M2Ri)

**Testgram** is a fork of [MyTelegram](https://github.com/loyldg/mytelegram) — a self-hosted C# (`.NET 10`) implementation of the Telegram server-side API (MTProto 2.0, **API Layer 237**), built on CQRS / Event Sourcing (EventFlow), MongoDB, RabbitMQ, Redis, MinIO, plus bundled Go services for group-call SFU and 1:1 call relay, and a standalone web developer portal (`my.telegram.org` equivalent).

---

## Supported Features

### Protocol & Transports
- **Canonical API Layer `237`** with **universal schema-driven MTProto layer transcoding (`Layers 2–237`)** in `GatewayServer`, allowing older and newer official clients to interoperate with zero rewrite overhead on Layer 237
- **MTProto 2.0 Transports**: `Abridged`, `Intermediate`, `Padded Intermediate`, `Full`, `Obfuscated2`, **MTProxy** (standard, `dd` padded, and `ee` **FakeTLS**), **WebSocket** (`ws`/`wss`), and **HTTP/HTTPS** (`/api`, `/apiw1`, `/api_test` with `http_wait` long polling)
- Temporary auth keys (PFS), Quick ACK, GZip push compression, handshake rate limiting, and strict `api_id` / `api_hash` validation

### Authentication, Security & Accounts
- Phone login via in-app code, SMS (**Twilio**, **Vonage**, or the bundled **Telegram Verification Bot**), or **Email verification code**
- **OAuth Email Verification** (Google & Apple JWKS JWT verification)
- **Passkey Login** (WebAuthn), **QR Login** (`ExportLoginToken` / `ImportLoginToken`), and Web Token Login
- **2FA (SRP)** with recovery email, `account.getTmpPassword`, 24-hour session freshness guards (`FRESH_*`), active session/device management, and Web Authorizations (OAuth URL auth)
- **Privacy Settings**, **Blocklist** (users, replies, stories/profile/messaging enforcement), **Account Deletion** (incl. 2FA delayed deletion & self-destruct TTL), **Telegram Takeout** (data export sessions, split ranges, left channels & file forwarding), and **Telegram Passport** (encrypted blind relay)
- **Profile & Contacts**: bios, contact notes, server-side animated video avatars, accent colors, birthdays, personal channels, main profile tabs, saved music, star rating, close friends, contact import/search/statuses, and **Multiple Usernames** (incl. Fragment NFT collectible usernames & phone numbers)

### Messaging, Chats & Moderation
- **Private Chats**, **Legacy Basic Groups**, **Supergroups**, **Broadcast Channels**, **Forum Topics**, **Discussion Threads**, and **End-to-End Encrypted Secret Chats**
- **Saved Messages** (subdialogs, reaction tags, pins, history & search), **Message Drafts** (per-dialog & per-topic), **Scheduled Messages**, **Auto-Delete / History TTL**, **Pinning**, **Mentions**, **Live Locations**, **Polls**, **Todo Lists** (collaborative checklists), and **Chat History Import**
- **Message Reactions** (regular, custom emoji & paid reactions) & **Message Effects**
- **Fact Checks**, **Content Protection** (`noforwards` in channels, private chats, bots & stories), **Action Bar / Peer Settings**, and **Top Peer Rating**
- **Folders** (Dialog Filters) & **Shared Folders** (Chatlists)
- **Channel Direct Messages** (Monoforum / paid messages) and **Suggested Posts** (monoforum escrow & nanostars)
- **Moderation & Administration**: **Admin Logs (Recent Actions)**, **Native Anti-Spam** for supergroups (local deterministic classifier with burst deletion, admin-log attribution & false-positive reporting — see [docs/native-antispam.md](docs/native-antispam.md)), channel ownership transfer, invite peeking, and member ranks

### Media, Stickers, Emoji & Appearance
- **Files & Media**: MinIO object storage, expiring **File References** (`Off` / `LogOnly` / `Enforce`), **Server-Side Video Processing** (multi-quality channel renditions via `ffmpeg`), **Animated Video Avatars**, **Self-Hosted CDN** (`help.getCdnConfig` / `upload.getCdnFile*`), and proxied **Web Files** (`upload.getWebFile` incl. geo tiles & audio cover lookup)
- **WebPage Previews & Instant View** (SSRF-safe HTML/metadata & photo scraper)
- **Stickers, Masks & Emoji**: sticker sets, featured/installed lists, custom emoji in messages & statuses, animated emoji (with soundbites), emoji category taxonomy & localized keyword search, curated default profile/group/background emoji pickers, and **Animated Dice**
- **GIFs**: saved GIFs and built-in **`@gif`** inline search (local + Tenor)
- **Notification Sounds (Ringtones)** (audio probing & automatic MP3 conversion)
- **Themes & Wallpapers**: cloud themes, emoji & collectible-gift chat themes, catalogue + custom wallpapers
- **Stories**: photo/video stories, albums, live streams, privacy controls & view tracking

### Speech, Translation & AI
- **Voice & Video-Note Transcription** (`messages.transcribeAudio` via Deepgram or OpenAI-compatible Whisper APIs, with weekly non-Premium trials)
- **Message Translation** (`messages.translateText` via DeepL, preserving UTF-16 formatting entities with response caching)
- **AI Compose & Summarization** (`messages.composeMessageWithAI` & `messages.summarizeText`, configurable OpenAI-compatible endpoint, disabled by default)

### Monetization, Premium, Stars & Gifts
- **Telegram Premium** (subscriptions, built-in **`@PremiumBot`**, configurable currency, non-Premium transfer speed limit / `FLOOD_PREMIUM_WAIT`)
- **Telegram Stars**: balance ledger, atomic debits & refunds, **Star Subscriptions**, **Paid Media** (channels & bots), **Paid Messages**, and business Star transfers
- **Star Gifts & Unique Collectibles**: regular & limited gifts, channel gifts, hide/show, unread mentions, **Gift Auctions**, collections, crafting, **Upgrades to Unique Gifts (NFTs)** with model/backdrop/pattern attributes & gift-type chat themes, and resale in **TON / Stars**
- **Giveaways & Boosts** (Premium/Stars giveaways, gift codes, boost slots, channel levels & perks)
- **Sponsored Messages** (channel/video/bot ads, sponsored peers, view/click/report) & **Revenue Analytics** (TON/Stars graphs, hourly impressions, 2FA withdrawal preflight)
- **Channel Statistics** (`stats.*`)

### Bots, Web Apps, Business & Developer Portal
- **Bot Platform**: built-in **`@BotFather`** (full command set & bot deletion), fail-closed **Layer 237 bot method allowlist** (172 permitted RPC methods), inline bots & inline message editing, **Third-Party Bot Verification**, **Affiliate / Star Ref** programs, and **Telegram Business** (business connections, bots, quick replies, hours, greeting/away messages)
- **Mini Apps / Web Events**: `tgWebAppData` HMAC, CloudStorage, prepared inline messages, attach menu, write access & OAuth URL auth
- **MyPortal (`MyTelegram.MyPortal`)**: standalone self-hosted web developer portal (`my.telegram.org` equivalent) for registering `api_id` / `api_hash`, uploading per-app FCM/WNS push credentials, and deleting accounts

### Calls, Live Streams & Push Notifications
- **1:1 Voice & Video Calls** (WebRTC + DH key exchange + bundled Go **UDP/TCP Reflector** + bundled **Coturn** with TURN REST ephemeral credentials)
- **Group Calls / Voice & Video Chats** (bundled Go dual-stack IPv4+IPv6 **SFU** with camera video, screen sharing, simulcast layer switching, RTCP NACK packet cache, server-side Ogg/Opus **recording** uploaded to Saved Messages, scheduled calls, and paid group-call messages / donor leaderboards)
- **Conference Calls** (end-to-end encrypted group calls)
- **Live Streams** (bundled MediaMTX **RTMP ingest + HLS** playback with multi-quality segments for group calls & live stories)
- **Push Notifications**: **FCM**, **APNS**, **WebPush (RFC 8291)**, **HMS (Huawei)**, **WNS (Windows)**, and internal webhooks (supporting per-app credentials from `api_apps`)
- **Language Packs** (incl. English & Russian, importable from Telegram)

---

## Architecture & Services

The Docker Compose stack (`docker/compose/docker-compose.yml`) runs the following services:

| Service | Role | Default Host Ports |
|---------|------|--------------------|
| `gateway-server` | MTProto 2.0 TCP/WS/HTTP/MTProxy gateway & universal Layer 2–237 transcoder | `20443`, `20543`, `20643`, `20644` (TCP), `30443`, `30444` (HTTP/WS) |
| `auth-server` | MTProto DH key exchange & handshake rate limiting | internal |
| `session-server` | Session multiplexing & push fan-out (vendor 1.49.237 / patched image) | internal |
| `messenger-command-server` | CQRS write side, EventFlow aggregates, video processing, transcription & antispam workers | internal |
| `messenger-query-server` | CQRS read side, queries, push notification delivery & speed limiting | internal |
| `file-server` | Media upload/download & gRPC document metadata (vendor 1.49.237) | internal |
| `sms-sender` | Login code delivery via Twilio, Vonage, or RabbitMQ (`bot/`) | internal |
| `data-seeder` | Seeds system bots (`@BotFather`, `@PremiumBot`, `@gif`, antispam actor), official `api_apps`, langpacks & MongoDB indexes | internal |
| `my-portal` | Self-hosted `my.telegram.org` web developer portal (`MyTelegram.MyPortal`) | `127.0.0.1:20880` |
| `coturn` | STUN/TURN server using TURN REST ephemeral credentials | `3478`, `3479` (TCP/UDP), `49152-49172/udp` |
| `sfu` | Go dual-stack WebRTC SFU for group & conference calls (`source/sfu`) | `32000/udp` |
| `reflector` | Go UDP (+ optional RFC 4571 TCP) relay for 1:1 calls (`source/reflector`) | `599/udp`, `599/tcp` |
| `rtmp-server` | MediaMTX RTMP ingest + HLS server for live streams | `1935/tcp`, `8888/tcp` |
| `mongodb`, `redis`, `rabbitmq`, `minio`, `minio-proxy` | Infrastructure (Mongo 8, Redis 8, RabbitMQ 3, MinIO + nginx 416 proxy) | internal |

---

## Running Testgram Server

### Quick Start with Docker

1. Clone the repository (recommended, so `docker-compose.yml`, `.env.example`, and `public.rsa.pem` are all in place):

```bash
git clone https://github.com/glebxdlolreal/testgram.git
cd testgram/docker/compose
cp .env.example .env
```

Or download the compose files directly:

```bash
curl -O https://raw.githubusercontent.com/glebxdlolreal/testgram/dev/docker/compose/docker-compose.yml
curl -O https://raw.githubusercontent.com/glebxdlolreal/testgram/dev/docker/compose/.env.example
curl -O https://raw.githubusercontent.com/glebxdlolreal/testgram/dev/docker/compose/public.rsa.pem
cp .env.example .env
```

2. Edit `.env`:
   - Replace every `YOUR_SERVER_IP` with your server's public IP address (`App__DcOptions__*`, `App__WebRtcConnections__0__Ip`, `App__GroupCallSfu__PublicIp`, `App__CallReflectors__0__Ip`, `App__RtmpStreamUrl`, `Portal__MtprotoServers__*`).
   - Replace all `CHANGE_ME*` secrets (RabbitMQ password & Erlang cookie, MinIO secret, `App__AccessHashSecretKey`, message/index encryption keys, SMTP password).
   - Generate and set `App__WebRtcConnections__0__AuthSecret` (`openssl rand -hex 32`) — **required** for `coturn` to start.
   - Generate and set `Portal__EncryptionKeyBase64` (`openssl rand -base64 32`) for `my-portal`.

3. Start the server (always use Docker Compose v2 with `-p mytelegram`):

```bash
mkdir -p ./data/mytelegram ./geoip
chmod -R a+w ./data/mytelegram
docker compose -p mytelegram up -d
```

> **Always pass `-p mytelegram`:** Running `docker compose` without `-p mytelegram` starts a second stack under a different project name and can lock MongoDB's data directory.

> **ARM hosts only:** If deploying on an ARM host (Apple Silicon, Raspberry Pi, AWS Graviton, etc.), set `DOCKER_PLATFORM=linux/arm64` in `.env` **before** the first `docker compose -p mytelegram up -d` so bundled images run natively instead of under `linux/amd64` emulation. On `x86_64`, the default `linux/amd64` requires no change.

> **Note on `messenger-query-server` mounts:** `docker-compose.yml` mounts `./geoip:/geoip:ro` (drop `GeoLite2-City.mmdb` into `docker/compose/geoip/` if you want GeoIP session countries) and `/var/www/html/update.json:/app/update.json:ro` (for client update notices — create an empty file or adjust the mount if unused).

---

### Configuration

All supported variables are documented in [docker/compose/.env.example](docker/compose/.env.example). Key groups:

#### Core, Storage & MTProto
| Variable | Description |
|----------|-------------|
| `DOCKER_PLATFORM` | Architecture for externally pulled images: `linux/amd64` (default) or `linux/arm64` |
| `App__DcOptions__0..3__IpAddress` | Public IP advertised for DC 1–5 via `help.getConfig` |
| `App__Servers__0..5__Enabled` / `Port` | Gateway listener ports (`20443`..`20644` TCP, `30443`..`30444` HTTP/WS); keep `App__Servers__0__Enabled=True` |
| `App__TempAuthKeyExpirationMinutes` | PFS temp-key cache lifetime (default `1500` = 25 h; keep above Android's 24 h) |
| `App__AccessHashSecretKey` | Random secret key used to sign access hashes (and default file-reference signing key) |
| `App__EncryptionConfig__MessageKeys__0__Key` / `IndexKeys__0__Key` | Base64 encryption-at-rest keys for stored messages & search indexes |
| `RabbitMQ__Connections__Default__Password` / `RabbitMQ__ErlangCookie` | RabbitMQ password and Erlang cookie (set cookie before first start) |
| `Minio__BucketName` / `Minio__SecretKey` | MinIO bucket (must be set, default `tg-files`) and secret key |
| `App__AutoSeedContent` | Opt-in idempotent index & content-manifest seeder in `data-seeder` (default `False`) |

#### Security, Auth & Transports
| Variable | Description |
|----------|-------------|
| `App__MtProxy__Secret` | Optional MTProxy secret (`32 hex`, `dd` + 32 hex, or `ee` + 32 hex + domain hex for FakeTLS) |
| `App__HttpTransport__Enabled` | Enable HTTP/HTTPS MTProto transport (`/api`, `/apiw1`, `/api_test`; default `True`) |
| `ALLOWED_ORIGINS` | Allowed WebSocket CORS origin(s) for WebK/WebA clients |
| `App__RejectDefaultPrivateKey` / `App__HandshakeRateLimit__*` | AuthServer RSA private-key guard and DH handshake rate limiter |
| `App__ApiApps__StrictValidation` / `AllowUnofficialSignUp` | Enforce registered `api_id` / `api_hash` (`true` by default) and restrict sign-ups to official apps |
| `App__FixedVerifyCode` | Fixed verification code for testing only (leave empty in production) |
| `App__PasskeyRpId` / `App__PasskeyRpName` | WebAuthn Relying Party ID & display name for Passkey login |
| `App__OAuth__GoogleClientIds__0` / `AppleClientIds__0` | Google / Apple OAuth client IDs for JWKS JWT email verification |
| `App__SessionFreshness__EnforceFreshness` / `MinSessionAgeSeconds` | 24-hour (`86400`) session age guard for sensitive account actions |
| `App__FileReferences__Mode` / `TtlHours` / `SecretKey` | Expiring file references: `Off`, `LogOnly` (recommended initial rollout), or `Enforce` |

#### Messaging, Media, AI, Speech & Translation
| Variable | Description |
|----------|-------------|
| `App__VideoProcessing__*` | Server-side channel video transcoding (`ffmpeg` heights `360`/`480`/`720`, CRF, preset, caps) |
| `App__Gifs__*` | Built-in `@gif` inline search limits and Tenor API settings |
| `App__WebFiles__*` | `upload.getWebFile` host allowlist, size cap, OSM geo tiles & iTunes audio cover lookup |
| `App__WebPages__*` | SSRF-safe WebPage preview & Instant View scraper settings |
| `App__Cdn__*` | Optional self-hosted CDN file serving (`App__Cdn__Enabled=False` by default) |
| `App__Transcription__*` | Voice/video-note transcription (`Deepgram` `nova-3` or `OpenAiCompatible`; disabled by default) |
| `App__Translation__*` | Message translation (`DeepL` free/pro API, entity preservation & cache; disabled by default) |
| `App__Ai__*` | AI message composition & summarization endpoint (disabled by default) |
| `App__AntiSpam__Enabled` | Local native supergroup anti-spam filter (`True` by default) |
| `App__AccountDeletion__*` / `App__HistoryImport__Enabled` / `App__Takeout__*` | Account deletion (2FA delay & self-destruct), chat history import, and Takeout TTL settings |

#### Notifications, Email, Monetization & Portal
| Variable | Description |
|----------|-------------|
| `TelegramBotSms__*` / `TwilioSms__*` / `VonageSms__*` | Login-code delivery via RabbitMQ bot queue (default on), Twilio, or Vonage |
| `EmailSenderOptions__*` | SMTP settings for login email verification & 2FA recovery email |
| `App__Push__Enabled` & `App__Push__(Fcm\|Apns\|WebPush\|Hms\|Wns\|Internal)__*` | Push notification providers (disabled by default) |
| `Premium__Currency` / `Premium__SpeedLimit__*` | Premium pricing currency (`RUB` default) and non-Premium file-transfer speed cap |
| `App__Stripe__PublishableKey` / `SecretKey` | Optional Stripe keys for card payments (Stars / Premium) |
| `Portal__*` | `MyPortal` host port (`20880`), public domain, branding, encryption key & displayed MTProto endpoints |

---

### Developer Portal (`MyPortal`) & `api_id` / `api_hash`

`my-portal` (`MyTelegram.MyPortal`) is a self-hosted equivalent of `my.telegram.org`, exposed locally on `127.0.0.1:${Portal__HostPort:-20880}`. Put it behind an HTTPS reverse proxy (nginx / Caddy) matching `Portal__PublicDomain`.

Features:
- Phone-number login using codes sent to the user's Testgram account
- Create and manage developer applications (`api_id` / `api_hash`)
- Upload per-app **FCM** service-account JSON and **WNS** credentials
- Account deletion web flow (`/delete` / `/deactivate`)

`data-seeder` automatically seeds the built-in official client applications (`ApiAppDataSeeder`). With `App__ApiApps__StrictValidation=true` (the default), custom MTProto clients (Telethon, TDLib, etc.) must use an `api_id` / `api_hash` created in `my-portal`.

---

### Voice, Video, Group Calls & Live Streams Setup

Calls and live streams are **fully bundled** in `docker-compose.yml` — no host Coturn installation is required:

- **`coturn`**: STUN/TURN using **TURN REST ephemeral credentials** (`--use-auth-secret` derived from `App__WebRtcConnections__0__AuthSecret`).
- **`sfu`**: Go dual-stack IPv4+IPv6 WebRTC SFU for group & conference calls (camera video, screen share, simulcast, RTCP NACK cache, Ogg/Opus recording).
- **`reflector`**: Go UDP (+ optional RFC 4571 TCP) relay for 1:1 calls.
- **`rtmp-server`**: MediaMTX RTMP ingest + HLS server for group-call live streams and live stories.

Configure calls & streaming in `.env`:

```bash
# STUN/TURN (Coturn with TURN REST ephemeral auth — REQUIRED for calls)
App__WebRtcConnections__0__Ip=YOUR_SERVER_IP
App__WebRtcConnections__0__Ipv6=
App__WebRtcConnections__0__Port=3478
App__WebRtcConnections__0__Turn=True
App__WebRtcConnections__0__Stun=True
App__WebRtcConnections__0__UserName=testgram
App__WebRtcConnections__0__Password=CHANGE_ME
# Generate with: openssl rand -hex 32
App__WebRtcConnections__0__AuthSecret=CHANGE_ME_TURN_REST_SECRET

# Group Call SFU
App__GroupCallSfu__Url=http://sfu:8090
App__GroupCallSfu__UdpPort=32000
App__GroupCallSfu__PublicIp=YOUR_SERVER_IP
App__GroupCallSfu__PublicIpv6=

# 1:1 Call Reflector
App__CallReflectors__0__Ip=YOUR_SERVER_IP
App__CallReflectors__0__Ipv6=
App__CallReflectors__0__Port=599
App__CallReflectors__0__TcpPort=599
App__CallReflectors__0__Id=2574219217251
App__CallReflectors__0__Tcp=False
# Set to ":599" (and Tcp=True above) to enable RFC 4571 TCP relay
REFLECTOR_TCP_ADDR=

# RTMP / HLS (group-call live streams & live stories)
App__RtmpStreamUrl=rtmp://YOUR_SERVER_IP:1935/live
App__RtmpHlsUrl=http://rtmp-server:8888/live
RTMP_PORT=1935
RTMP_HLS_PORT=8888
```

Open the required firewall ports:
- **Gateway (MTProto)**: `20443`, `20543`, `20643`, `20644` (TCP), `30443`, `30444` (HTTP/WS if using web clients)
- **Coturn (STUN/TURN)**: `3478/tcp`, `3478/udp`, `3479/tcp`, `3479/udp`, `49152-49172/udp`
- **SFU (Group Calls)**: `32000/udp`
- **Reflector (1:1 Calls)**: `599/udp` (and `599/tcp` if TCP relay is enabled)
- **RTMP (Live Streams)**: `1935/tcp`

MongoDB call indexes are created automatically on first start by `data-seeder`. To run them manually:

```bash
cd scripts && ./setup_call_indexes.sh
```

See [docs/CALLS_SETUP.md](docs/CALLS_SETUP.md) ([Русский](docs/CALLS_SETUP.ru.md)) for full setup and architecture details.

---

## Troubleshooting

### Clients get `ConnectionRefusedError` (connection to server fails)

If clients fail to connect with `ConnectionRefusedError` while the host is reachable, the gateway is likely not listening on port **20443** (DC1).

**Cause:** `App__Servers__0__Enabled` is unset/commented in `.env`. Because `docker-compose.yml` passes this variable to `gateway-server`, an empty value can drop server 0 from config.

**Fix:** Ensure `.env` has an active line:

```bash
App__Servers__0__Enabled=True
```

Recreate the gateway and confirm it listens on `20443`:

```bash
cd docker/compose
docker compose -p mytelegram up -d --force-recreate gateway-server
docker compose -p mytelegram logs gateway-server | grep 20443
```

### `file-server` spams `Bucket name cannot be empty` / media doesn't load

If `file-server` logs `Minio.Exceptions.InvalidBucketNameException: Bucket name cannot be empty`, ensure `.env` contains active lines:

```bash
Minio__BucketName=tg-files
Minio__CreateBucketIfNotExists=True
```

Then recreate `file-server`:

```bash
cd docker/compose
docker compose -p mytelegram up -d --force-recreate file-server
```

### `file-server` spams `NullReferenceException` in `MinioStoringHelper.GetAsync` / downloads stall

The MinIO .NET SDK bundled in the upstream `mytelegram-file-server` image throws `NullReferenceException` when MinIO returns `416 Range Not Satisfiable` on the final chunk of a download. The stack routes `file-server` through **`minio-proxy`** (a lightweight nginx proxy that rewrites `416` to an empty `200`, configured by default via `Minio__FileServerEndpoint=minio-proxy:9000`).

If you see this error, make sure `minio-proxy` is running and `file-server` points at it:

```bash
cd docker/compose
docker compose -p mytelegram up -d minio-proxy
docker compose -p mytelegram up -d --force-recreate file-server
```

### Media stuck or clients receive `-404` after being offline overnight (PFS temp keys)

Android clients bind temporary auth keys for 24 hours. Keep `App__TempAuthKeyExpirationMinutes=1500` (25 hours) so clients rotate keys before `session-server` evicts them. Note that `session-server` stores PFS temp keys in memory, so restarting `session-server` invalidates active temp keys until clients automatically re-handshake.

### Media downloads fail with `FILE_REFERENCE_EXPIRED` / `FILE_REFERENCE_INVALID`

Check `App__FileReferences__Mode` in `.env`. Always deploy on `LogOnly` first, monitor logs for any path emitting an invalid reference, and switch to `Enforce` only once logs are clean.

### `coturn` refuses to start on `docker compose up`

`docker-compose.yml` requires `App__WebRtcConnections__0__AuthSecret` to be non-empty. Generate one with `openssl rand -hex 32` and add it to `.env`.

---

## Building Docker Images & Running Tests

### Run Unit & Integration Tests (`.NET 10`)

```bash
dotnet test source/MyTelegram.slnx
```

### Build All Docker Images

```bash
# Linux amd64 (builds command-server, query-server, sms-sender, gateway-server,
# auth-server, data-seeder, sfu, reflector, and my-portal)
cd build/docker && ./build-all-amd64.sh

# Linux arm64 (also run ./11.build-my-portal.sh if deploying my-portal on arm64)
cd build/docker && ./build-all-arm64.sh
```

Individual build scripts in `build/docker/`:
- `1.build-messenger-command-server.sh`
- `2.build-messenger-query-server.sh`
- `4.build-sms-sender.sh`
- `5.build-gateway-server.sh`
- `6.build-auth-server.sh`
- `7.build-data-seeder.sh`
- `8.build-sfu.sh`
- `9.build-reflector.sh`
- `10.build-session-server-patched.sh` (patches the vendor 1.49.237 `session-server` image for bot-allowed methods; used by `docker/compose/docker-compose.override.yml`)
- `11.build-my-portal.sh`

---

## Clients

| Platform | Repository |
|----------|------------|
| Android | https://github.com/glebxdlolreal/testgram-android |
| Desktop (TDesktop) | https://github.com/glebxdlolreal/testgram-tdesktop |
| iOS | https://github.com/loyldg/mytelegram-iOS |
| WebK | https://github.com/loyldg/mytelegram-webk |
| WebA | https://github.com/loyldg/mytelegram-weba |

### Configure Clients
1. Clone the client source code.
2. Search for `YOUR_SERVER_IP` in all files and replace it with your own server IP.
3. Because `GatewayServer` performs universal schema-driven transcoding across **Layers 2–237**, both older and newer clients work against the Layer 237 backend. If your client uses a custom `api_id` / `api_hash`, register it in `my-portal` (or set `App__ApiApps__StrictValidation=false` for local testing).

---

## Verification Bot

The repo includes a Telegram login-code delivery bot (`bot/bot.py`) that consumes verification codes from the durable RabbitMQ queue (`telegram-bot-codes` — no HTTP port exposed) and sends them to users who linked their phone number via `/start`.

Features:
- `RABBITMQ_URL=AUTO` resolves the `mytelegram-rabbitmq-1` container IP via `docker inspect` and re-resolves automatically on reconnect
- Supports running multiple bots simultaneously (`BOT_TOKEN`, `BOT_TOKEN1`, `BOT_TOKEN2`, ...)
- Configurable linked-number limit (`MAX_NUMBERS`, default `2`), E.164 phone regex (`ALLOWED_PHONE_REGEX`), and optional SOCKS5/HTTP `PROXY_URL`

```bash
cd bot
cp .env.example .env
# Edit .env with your BOT_TOKEN(s), RabbitMQ credentials, and optional PROXY_URL
python3 bot.py
```

---

## Admin Guides & Content Seeders

All shell helper scripts in `scripts/` auto-detect the running Docker Compose project via `scripts/compose-helper.sh`.

### Give Stars to a User

```bash
cd scripts && ./give-stars.sh <user_id> <stars_amount>
# Example: ./give-stars.sh 2010001 1000
```

This updates `star-balances` and records a transaction in `star-transactions`. To do it manually via `mongosh tg`:

```js
// 1. Add balance
db['star-balances'].updateOne(
  { UserId: NumberLong('USER_ID') },
  { $inc: { Balance: NumberLong('1000') } },
  { upsert: true }
);

// 2. Record transaction
db['star-transactions'].insertOne({
  _id: new ObjectId().toString(),
  TransactionId: new ObjectId().toString(),
  UserId: NumberLong('USER_ID'),
  Amount: NumberLong('1000'),
  Gift: false,
  Refund: false,
  Date: Math.floor(Date.now() / 1000),
  Title: 'Admin top-up',
  PeerUserId: null,
  PeerChannelId: null
});
```

> Find a user's ID via `db['eventflow-userreadmodel'].find({ UserName: 'username' })`.

### Star Gifts, Upgrades & Gift-Type Themes

Seed a full set of sample gifts and upgrade variants (models, backdrops, patterns):

```bash
cd scripts && ./init-star-gifts.sh
```

Release a chat theme for **all** existing and future unique collectibles (NFTs) of a given `GiftId`:

```bash
cd scripts && ./release-gift-theme.sh <gift_id> <center_color> [edge_color] [pattern_color] [text_color]
# Example: ./release-gift-theme.sh 900 0x3390ec 0x6fb1f6 0x8ac5f8 0xffffff
```

To add a gift, saved gift, or upgrade attribute manually (`mongosh tg`):

```js
// Add a star gift to catalogue
db['star-gifts'].insertOne({
  GiftId: NumberLong('1001'),
  Stars: NumberLong('50'),
  ConvertStars: NumberLong('40'),
  UpgradeStars: NumberLong('1000'),   // null/0 = not upgradeable
  Limited: false,
  SoldOut: false,
  Birthday: false,
  RequirePremium: false,
  LimitedPerUser: false,
  AvailabilityTotal: 10000,
  AvailabilityRemains: 10000,
  Title: 'My Gift',
  DocumentId: NumberLong('DOCUMENT_ID'),
  DocumentAccessHash: NumberLong('ACCESS_HASH'),
  DocumentDate: Math.floor(Date.now() / 1000),
  MimeType: 'application/x-tgsticker',
  DocumentSize: NumberLong('50000'),
  DcId: 2,
  IsAuction: false,
  RandomId: NumberLong('1')
});

// Add upgrade attributes (model / backdrop / pattern) to star-gift-upgrade-config
db['star-gift-upgrade-config'].insertMany([
  {
    Type: 'model',
    Name: 'Rare Model',
    RarityPermille: 100,              // weight out of 1000 (higher = more common)
    DocumentId: NumberLong('STICKER_DOCUMENT_ID'),
    DocumentAccessHash: NumberLong('ACCESS_HASH'),
    DocumentDate: Math.floor(Date.now() / 1000),
    MimeType: 'application/x-tgsticker',
    DocumentSize: NumberLong('50000'),
    DcId: 2
  },
  {
    Type: 'backdrop',
    Name: 'Golden',
    RarityPermille: 50,
    BackdropId: 1,
    CenterColor: 0xF1C40F,
    EdgeColor: 0xD4AC0D,
    PatternColor: 0xF9E79F,
    TextColor: 0xFFFFFF
  },
  {
    Type: 'pattern',
    Name: 'Stars',
    RarityPermille: 200,
    DocumentId: NumberLong('PATTERN_DOCUMENT_ID'),
    DocumentAccessHash: NumberLong('ACCESS_HASH'),
    DocumentDate: Math.floor(Date.now() / 1000),
    MimeType: 'application/x-tgsticker',
    DocumentSize: NumberLong('40000'),
    DcId: 2
  }
]);
```

### Fragment NFT Usernames

Seed sample Fragment collectibles (`fragment_collectibles`):

```bash
cd scripts && ./init-fragment-nft.sh
```

Assign or revoke a collectible username for a user, bot, or channel/supergroup:

```bash
cd scripts
./assign-nft-username.sh <user_id> <nft_username>
./assign-nft-username.sh --channel <channel_id> <nft_username>
./assign-nft-username.sh --revoke <user_id> <nft_username>
```

`messenger-command-server` picks up pending assignments within seconds and attaches them through the peer's aggregate (starting disabled until toggled on via `account.toggleUsername` / `channels.toggleUsername` / `bots.toggleUsername`; ordering is controlled by `reorderUsernames`).

To insert a collectible manually (`mongosh tg`):

```js
db.fragment_collectibles.insertOne({
  _id: 'fragment-username-myusername',
  type: 'username',             // "username" or "phone"
  username: 'myusername',
  phone: null,                  // required if type="phone"
  purchase_date: Math.floor(Date.now() / 1000),
  currency: 'USD',
  amount: 14500,                // 145.00 USD
  crypto_currency: 'TON',
  crypto_amount: NumberLong('50000000000'),
  url: 'https://fragment.com/username/myusername'
});
```

### Content & Media Seeders

Official Telegram media assets (reactions, stickers, emoji categories, wallpapers, etc.) are loaded dynamically from MongoDB and MinIO — no C# code regeneration or image rebuild is required after importing.

Example — seeding message reactions:

```bash
cd scripts

# 1. Download reaction assets from Telegram (~50 MB)
TG_API_ID=your_api_id \
TG_API_HASH=your_api_hash \
TG_PHONE=+1234567890 \
python3 seed_reactions.py --download

# 2. Import into MinIO + MongoDB ('reactions' collection)
MONGO_URL=mongodb://localhost:27017 \
MINIO_ENDPOINT=localhost:9000 \
MINIO_ACCESS_KEY=your_key \
MINIO_SECRET_KEY=your_secret \
python3 seed_reactions.py --import
```

Other maintained seeders & utility scripts in `scripts/`:

| Script | Purpose |
|--------|---------|
| `seed_reactions.py` | Animated message reactions (`reactions` collection + MinIO) |
| `seed_effects.py` | Message effects (`messages.getAvailableEffects`) |
| `seed_stickers.py` & `seed_sticker_set_flags.py` | Sticker sets, masks, custom emoji sets & trending flags |
| `seed_emoji_categories.py` | Emoji category taxonomy & `EmojiCategories` icon set |
| `seed_emoji_keywords.py` | Localized emoji search keywords |
| `seed_emoji_sounds.py` | Animated-emoji click soundbites (`emojies_sounds`) |
| `seed_default_emoji_lists.py` | Curated profile/group/background custom-emoji pickers |
| `seed_wallpapers.py` & `init-wallpapers-themes.sh` | Official wallpaper catalogue (incl. image/pattern bodies) & themes |
| `seed_premium_promo.py` | Telegram Premium promo videos & media |
| `import_all_telegram_langpacks.py` | Import Telegram language packs |
| `setup_search_indexes.sh` / `setup_call_indexes.sh` | Manual MongoDB search & call index setup |
| `refund-giveaway.sh` | Admin refund for a channel giveaway |

---

## Documentation

- [docs/CALLS_SETUP.md](docs/CALLS_SETUP.md) ([Русский](docs/CALLS_SETUP.ru.md)) — Voice, video, group calls, SFU, reflector & RTMP/HLS setup
- [docs/native-antispam.md](docs/native-antispam.md) — Local native supergroup anti-spam rules, metrics & Channel Pts migration notes
- [docs/development-reference.md](docs/development-reference.md) — Detailed protocol notes, MongoDB collection catalogue & debugging reference
- [AGENTS.md](AGENTS.md) — Developer guide & engineering rules for contributors

---

## Support Testgram

If you find Testgram helpful, please consider giving the project a ⭐️.

## Feedback

- Contact author: https://t.me/glebxdlol
- Testgram Channel: https://t.me/testgramrofl
- Discussion Group: https://t.me/+etFTfnAPU7Q1M2Ri
