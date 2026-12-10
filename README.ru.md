# Testgram

[![API Layer](https://img.shields.io/badge/API_Layer-237-blueviolet)](https://corefork.telegram.org/methods)
[![Layer Transcoding](https://img.shields.io/badge/Client_Compatibility-Layers_2--237-informational)](source/src/MyTelegram.LayerTranscoding)
[![MTProto](https://img.shields.io/badge/MTProto_Protocol-2.0-green)](https://corefork.telegram.org/mtproto/)
[![.NET](https://img.shields.io/badge/.NET-10.0-512bd4)](https://dotnet.microsoft.com/)
[![Fork](https://img.shields.io/badge/fork-loyldg%2Fmytelegram-blue)](https://github.com/loyldg/mytelegram)
[![Testgram Channel](https://img.shields.io/badge/Subscribe-_Testgram_Channel-0088cc)](https://t.me/testgramrofl)
[![Testgram Discussion Group](https://img.shields.io/badge/Join_-Testgram_Discussion_Group-0088cc)](https://t.me/+etFTfnAPU7Q1M2Ri)

**Testgram** — форк [MyTelegram](https://github.com/loyldg/mytelegram), самохостируемая реализация серверной части Telegram на C# (`.NET 10`) с поддержкой MTProto 2.0 и **API Layer 237**. Построен на базе CQRS / Event Sourcing (EventFlow), MongoDB, RabbitMQ, Redis и MinIO, включает встроенные Go-сервисы SFU для групповых звонков и релей для звонков 1:1, а также отдельный веб-портал разработчика (аналог `my.telegram.org`).

---

## Поддерживаемые функции

### Протокол и транспорты
- **Канонический API Layer `237`** с **универсальным транскодингом слоёв MTProto по схемам (`Layers 2–237`)** в `GatewayServer` — старые и новые официальные клиенты работают без конфликтов, при этом для Layer 237 перепаковка не требуется
- **Транспорты MTProto 2.0**: `Abridged`, `Intermediate`, `Padded Intermediate`, `Full`, `Obfuscated2`, **MTProxy** (обычный, `dd` с паддингом и `ee` **FakeTLS**), **WebSocket** (`ws`/`wss`) и **HTTP/HTTPS** (`/api`, `/apiw1`, `/api_test` с long polling `http_wait`)
- Временные ключи авторизации (PFS), Quick ACK, GZip-сжатие пушей, ограничение частоты рукопожатий (handshake rate limiting) и строгая проверка `api_id` / `api_hash`

### Авторизация, безопасность и аккаунты
- Вход по номеру телефона: код в приложении, SMS (**Twilio**, **Vonage** или встроенный **Telegram-бот верификации**) либо **код верификации на email**
- **OAuth-верификация email** (проверка JWT через JWKS для Google и Apple)
- **Вход через Passkey** (WebAuthn), **вход по QR-коду** (`ExportLoginToken` / `ImportLoginToken`) и вход по веб-токену
- **Двухфакторная аутентификация (2FA / SRP)** с email для восстановления, `account.getTmpPassword`, 24-часовая проверка «свежести» сессии (`FRESH_*`), управление активными сессиями/устройствами и веб-авторизации (OAuth URL auth)
- **Настройки приватности**, **чёрный список (Blocklist)** (пользователи, ответы, ограничения в историях/профиле/сообщениях), **удаление аккаунта** (включая отложенное удаление при включённой 2FA и автоудаление по неактивности), **Telegram Takeout** (сессии экспорта данных, диапазоны, покинутые каналы и пересылка файлов) и **Telegram Passport** (зашифрованный слепой релей)
- **Профиль и контакты**: описание (bio), заметки о контактах, серверная обработка анимированных видеоаватаров, акцентные цвета, дни рождения, личные каналы, главные вкладки профиля, сохранённая музыка (Saved Music), рейтинг звёзд, близкие друзья, импорт/поиск/статусы контактов и **несколько username** (включая коллекционные NFT-имена и номера Fragment)

### Сообщения, чаты и модерация
- **Личные чаты**, **обычные (legacy) группы**, **супергруппы**, **каналы**, **темы форума**, **треды обсуждений** и **секретные чаты со сквозным шифрованием (Secret Chats)**
- **Избранное (Saved Messages)** (поддиалоги, теги-реакции, закрепы, история и поиск), **черновики сообщений** (на диалог и на тему), **отложенные сообщения**, **автоудаление / History TTL**, **закрепление**, **упоминания**, **геолокация в реальном времени (Live Location)**, **опросы**, **списки задач (Todo Lists)** и **импорт истории чатов**
- **Реакции на сообщения** (обычные, кастомные эмодзи и платные реакции) и **эффекты сообщений**
- **Факт-чек (Fact Check)**, **защита контента** (`noforwards` в каналах, личных чатах, ботах и историях), **панель действий (Action Bar / Peer Settings)** и **рейтинг частых контактов (Top Peers)**
- **Папки** (фильтры диалогов) и **общие папки** (Chatlists)
- **Директ канала** (Monoforum / платные сообщения) и **предложенные посты (Suggested Posts)** (эскроу в monoforum и nanostars)
- **Модерация и администрирование**: **журнал действий администраторов (Recent Actions)**, **встроенный антиспам (Native Anti-Spam)** для супергрупп (локальный детерминированный классификатор с пакетным удалением, записью в журнал действий и отправкой жалоб на ложные срабатывания — см. [docs/native-antispam.md](docs/native-antispam.md)), передача прав владельца канала, предпросмотр по ссылке-приглашению и ранги участников

### Медиа, стикеры, эмодзи и оформление
- **Файлы и медиа**: объектное хранилище MinIO, истекающие **File References** (`Off` / `LogOnly` / `Enforce`), **серверная обработка видео** (несколько качеств для видео в каналах через `ffmpeg`), **анимированные видеоаватары**, **собственный CDN** (`help.getCdnConfig` / `upload.getCdnFile*`) и проксируемые **веб-файлы** (`upload.getWebFile`, включая тайлы карт и поиск обложек аудио)
- **Превью ссылок (WebPage Previews) и Instant View** (SSRF-безопасный парсер метаданных и изображений)
- **Стикеры, маски и эмодзи**: наборы стикеров, списки рекомендуемых/установленных наборов, кастомные эмодзи в сообщениях и статусах, анимированные эмодзи (включая звуки), категории эмодзи и локализованный поиск по ключевым словам, подборки дефолтных эмодзи для аватаров/фонов и **анимированные кости (Dice)**
- **GIF**: сохранённые GIF и встроенный inline-поиск **`@gif`** (локальная база + Tenor)
- **Звуки уведомлений (Ringtones)** (анализ аудио и автоматическая конвертация в MP3)
- **Темы оформления и обои**: облачные темы, чат-темы по эмодзи и коллекционным подаркам, каталог обоев и пользовательские обои
- **Истории (Stories)**: фото/видео, альбомы, прямые эфиры, настройки приватности и учёт просмотров

### Распознавание речи, перевод и ИИ
- **Расшифровка голосовых и видеосообщений** (`messages.transcribeAudio` через Deepgram или OpenAI-совместимый Whisper API, с еженедельными пробными попытками для пользователей без Premium)
- **Перевод сообщений** (`messages.translateText` через DeepL с сохранением UTF-16 сущностей форматирования и кэшированием)
- **ИИ-помощник для написания и пересказа** (`messages.composeMessageWithAI` и `messages.summarizeText`, настраиваемый OpenAI-совместимый endpoint, по умолчанию отключён)

### Монетизация, Premium, Stars и подарки
- **Telegram Premium** (подписки, встроенный **`@PremiumBot`**, настраиваемая валюта, ограничение скорости передачи файлов без Premium / `FLOOD_PREMIUM_WAIT`)
- **Telegram Stars**: реестр балансов, атомарные списания и возвраты, **подписки за Stars**, **платные медиа (Paid Media)** в каналах и ботах, **платные сообщения** и бизнес-переводы Stars
- **Star Gifts и уникальные коллекционные подарки**: обычные и лимитированные подарки, подарки каналам, скрыть/показать, непрочитанные упоминания, **аукционы подарков**, коллекции, крафтинг, **апгрейд до уникальных подарков (NFT)** с атрибутами model/backdrop/pattern и чат-темами по типу подарка, перепродажа за **TON / Stars**
- **Розыгрыши (Giveaways) и бусты (Boosts)** (розыгрыши Premium/Stars, подарочные коды, слоты бустов, уровни и привилегии каналов)
- **Рекламные сообщения (Sponsored Messages)** (реклама в каналах, видео и ботах, sponsored peers, просмотры/клики/жалобы) и **аналитика доходов (Revenue)** (графики TON/Stars, почасовые показы, 2FA-проверка вывода)
- **Статистика каналов** (`stats.*`)

### Боты, Mini Apps, Business и портал разработчика
- **Платформа ботов**: встроенный **`@BotFather`** (полный набор команд и удаление ботов), fail-closed **белый список методов ботов для Layer 237** (172 разрешённых RPC-метода), inline-боты и редактирование inline-сообщений, **сторонняя верификация ботов**, **партнёрские программы (Affiliate / Star Ref)** и **Telegram Business** (бизнес-подключения, боты, быстрые ответы, часы работы, приветствия и сообщения об отсутствии)
- **Mini Apps / Web Events**: подпись `tgWebAppData` (HMAC), CloudStorage, подготовленные inline-сообщения, меню вложений, запрос прав на отправку сообщений и OAuth URL auth
- **MyPortal (`MyTelegram.MyPortal`)**: отдельный самохостируемый веб-портал разработчика (аналог `my.telegram.org`) для регистрации `api_id` / `api_hash`, загрузки учётных данных FCM/WNS на приложение и удаления аккаунта

### Звонки, трансляции и push-уведомления
- **Голосовые и видеозвонки 1:1** (WebRTC + DH-обмен ключами + встроенный Go **UDP/TCP рефлектор** + встроенный **Coturn** с эфемерными TURN REST учётными данными)
- **Групповые звонки / голосовые и видеочаты** (встроенный Go dual-stack IPv4+IPv6 **SFU** с видео с камеры, демонстрацией экрана, переключением слоёв simulcast, кэшем RTCP NACK, серверной **записью** Ogg/Opus с отправкой в Избранное, запланированными звонками и платными сообщениями / рейтингом донаторов)
- **Конференц-звонки** (групповые звонки со сквозным шифрованием)
- **Прямые трансляции** (встроенный MediaMTX **RTMP-инжест + HLS** с сегментами разного качества для групповых звонков и live-историй)
- **Push-уведомления**: **FCM**, **APNS**, **WebPush (RFC 8291)**, **HMS (Huawei)**, **WNS (Windows)** и внутренние вебхуки (с поддержкой пер-приложенческих ключей из `api_apps`)
- **Языковые пакеты** (включая английский и русский, с импортом из Telegram)

---

## Архитектура и сервисы

Стек Docker Compose (`docker/compose/docker-compose.yml`) включает следующие сервисы:

| Сервис | Назначение | Порты хоста по умолчанию |
|--------|------------|--------------------------|
| `gateway-server` | Шлюз MTProto 2.0 (TCP/WS/HTTP/MTProxy) и универсальный транскодер слоёв 2–237 | `20443`, `20543`, `20643`, `20644` (TCP), `30443`, `30444` (HTTP/WS) |
| `auth-server` | DH-обмен ключами MTProto и ограничение частоты рукопожатий | внутренний |
| `session-server` | Мультиплексирование сессий и рассылка обновлений (vendor 1.49.237 / пропатченный образ) | внутренний |
| `messenger-command-server` | CQRS write-сервер, агрегаты EventFlow, обработка видео, транскрибация и антиспам | внутренний |
| `messenger-query-server` | CQRS read-сервер, запросы, отправка push-уведомлений и лимиты скорости скачивания | внутренний |
| `file-server` | Загрузка/скачивание медиа и gRPC-метаданные документов (vendor 1.49.237) | внутренний |
| `sms-sender` | Отправка кодов входа через Twilio, Vonage или RabbitMQ (`bot/`) | внутренний |
| `data-seeder` | Инициализация системных ботов (`@BotFather`, `@PremiumBot`, `@gif`, антиспам-актор), официальных `api_apps`, языковых пакетов и индексов MongoDB | внутренний |
| `my-portal` | Самохостируемый веб-портал разработчика, аналог `my.telegram.org` (`MyTelegram.MyPortal`) | `127.0.0.1:20880` |
| `coturn` | STUN/TURN-сервер с эфемерной TURN REST-авторизацией | `3478`, `3479` (TCP/UDP), `49152-49172/udp` |
| `sfu` | Go dual-stack WebRTC SFU для групповых и конференц-звонков (`source/sfu`) | `32000/udp` |
| `reflector` | Go UDP (+ опционально RFC 4571 TCP) релей для звонков 1:1 (`source/reflector`) | `599/udp`, `599/tcp` |
| `rtmp-server` | MediaMTX RTMP-инжест + HLS-сервер для трансляций | `1935/tcp`, `8888/tcp` |
| `mongodb`, `redis`, `rabbitmq`, `minio`, `minio-proxy` | Инфраструктура (Mongo 8, Redis 8, RabbitMQ 3, MinIO + nginx-прокси для 416) | внутренние |

---

## Запуск сервера Testgram

### Быстрый старт через Docker

1. Клонируйте репозиторий (рекомендуется, чтобы на месте были `docker-compose.yml`, `.env.example` и `public.rsa.pem`):

```bash
git clone https://github.com/glebxdlolreal/testgram.git
cd testgram/docker/compose
cp .env.example .env
```

Либо скачайте файлы Compose напрямую:

```bash
curl -O https://raw.githubusercontent.com/glebxdlolreal/testgram/dev/docker/compose/docker-compose.yml
curl -O https://raw.githubusercontent.com/glebxdlolreal/testgram/dev/docker/compose/.env.example
curl -O https://raw.githubusercontent.com/glebxdlolreal/testgram/dev/docker/compose/public.rsa.pem
cp .env.example .env
```

2. Отредактируйте `.env`:
   - Замените все вхождения `YOUR_SERVER_IP` на публичный IP-адрес сервера (`App__DcOptions__*`, `App__WebRtcConnections__0__Ip`, `App__GroupCallSfu__PublicIp`, `App__CallReflectors__0__Ip`, `App__RtmpStreamUrl`, `Portal__MtprotoServers__*`).
   - Замените все секреты `CHANGE_ME*` (пароль и Erlang-cookie RabbitMQ, секретный ключ MinIO, `App__AccessHashSecretKey`, ключи шифрования сообщений и индексов, пароль SMTP).
   - Сгенерируйте и задайте `App__WebRtcConnections__0__AuthSecret` (`openssl rand -hex 32`) — **обязательно** для запуска `coturn`.
   - Сгенерируйте и задайте `Portal__EncryptionKeyBase64` (`openssl rand -base64 32`) для `my-portal`.

3. Запустите сервер (всегда используйте Docker Compose v2 с флагом `-p mytelegram`):

```bash
mkdir -p ./data/mytelegram ./geoip
chmod -R a+w ./data/mytelegram
docker compose -p mytelegram up -d
```

> **Всегда передавайте `-p mytelegram`:** запуск `docker compose` без `-p mytelegram` поднимает второй стек под другим именем проекта и может заблокировать каталог данных MongoDB.

> **Только для ARM-хостов:** при развёртывании на ARM-архитектуре (Apple Silicon, Raspberry Pi, AWS Graviton и т.п.) задайте `DOCKER_PLATFORM=linux/arm64` в `.env` **до** первого запуска `docker compose -p mytelegram up -d`, чтобы сторонние образы работали нативно без эмуляции `linux/amd64`. На обычных `x86_64`-серверах ничего менять не нужно — по умолчанию используется `linux/amd64`.

> **Примечание о томах `messenger-query-server`:** `docker-compose.yml` монтирует `./geoip:/geoip:ro` (поместите туда `GeoLite2-City.mmdb`, если нужно определение стран для сессий по GeoIP) и `/var/www/html/update.json:/app/update.json:ro` (для уведомлений об обновлениях клиентов — создайте пустой файл или уберите/скорректируйте монтирование, если не используется).

---

### Конфигурация

Все доступные переменные подробно описаны в [docker/compose/.env.example](docker/compose/.env.example). Основные группы:

#### Базовые параметры, хранилище и MTProto
| Переменная | Описание |
|------------|----------|
| `DOCKER_PLATFORM` | Архитектура для сторонних образов: `linux/amd64` (по умолчанию) или `linux/arm64` |
| `App__DcOptions__0..3__IpAddress` | Публичный IP, отдаваемый для DC 1–5 через `help.getConfig` |
| `App__Servers__0..5__Enabled` / `Port` | Порты шлюза (`20443`..`20644` TCP, `30443`..`30444` HTTP/WS); обязательно держите `App__Servers__0__Enabled=True` |
| `App__TempAuthKeyExpirationMinutes` | Время жизни кэша временных ключей PFS (по умолчанию `1500` = 25 ч; должно превышать 24 ч Android-клиента) |
| `App__AccessHashSecretKey` | Случайный секрет для подписи access hash (и секрет по умолчанию для file_reference) |
| `App__EncryptionConfig__MessageKeys__0__Key` / `IndexKeys__0__Key` | Base64-ключи шифрования хранимых сообщений и поисковых индексов |
| `RabbitMQ__Connections__Default__Password` / `RabbitMQ__ErlangCookie` | Пароль RabbitMQ и Erlang cookie (задайте cookie до первого запуска) |
| `Minio__BucketName` / `Minio__SecretKey` | Имя бакета MinIO (должно быть задано, по умолчанию `tg-files`) и секретный ключ |
| `App__AutoSeedContent` | Опциональный идемпотентный сидер индексов и манифестов контента в `data-seeder` (по умолчанию `False`) |

#### Безопасность, авторизация и транспорты
| Переменная | Описание |
|------------|----------|
| `App__MtProxy__Secret` | Опциональный секрет MTProxy (`32 hex`, `dd` + 32 hex или `ee` + 32 hex + hex домена для FakeTLS) |
| `App__HttpTransport__Enabled` | Включение HTTP/HTTPS-транспорта MTProto (`/api`, `/apiw1`, `/api_test`; по умолчанию `True`) |
| `ALLOWED_ORIGINS` | Разрешённые CORS-источники WebSocket для клиентов WebK/WebA |
| `App__RejectDefaultPrivateKey` / `App__HandshakeRateLimit__*` | Защита от дефолтного RSA-ключа и лимитер частоты DH-рукопожатий в AuthServer |
| `App__ApiApps__StrictValidation` / `AllowUnofficialSignUp` | Строгая проверка зарегистрированных `api_id` / `api_hash` (по умолчанию `true`) и ограничение регистрации официальными клиентами |
| `App__FixedVerifyCode` | Фиксированный код подтверждения только для тестирования (оставьте пустым в продакшене) |
| `App__PasskeyRpId` / `App__PasskeyRpName` | WebAuthn Relying Party ID и отображаемое имя для входа по Passkey |
| `App__OAuth__GoogleClientIds__0` / `AppleClientIds__0` | Client ID для Google / Apple OAuth JWKS JWT-верификации email |
| `App__SessionFreshness__EnforceFreshness` / `MinSessionAgeSeconds` | 24-часовая (`86400`) проверка возраста сессии для критичных действий аккаунта |
| `App__FileReferences__Mode` / `TtlHours` / `SecretKey` | Режим проверки истекающих `file_reference`: `Off`, `LogOnly` (рекомендуется для первичного запуска) или `Enforce` |

#### Сообщения, медиа, ИИ, речь и перевод
| Переменная | Описание |
|------------|----------|
| `App__VideoProcessing__*` | Серверное перекодирование видео в каналах (`ffmpeg`: высоты `360`/`480`/`720`, CRF, preset, лимиты) |
| `App__Gifs__*` | Лимиты встроенного inline-поиска `@gif` и настройки Tenor API |
| `App__WebFiles__*` | Белый список хостов для `upload.getWebFile`, лимит размера, тайлы OSM и поиск обложек iTunes |
| `App__WebPages__*` | Настройки SSRF-безопасного парсера WebPage-превью и Instant View |
| `App__Cdn__*` | Опциональный собственный CDN для раздачи файлов (`App__Cdn__Enabled=False` по умолчанию) |
| `App__Transcription__*` | Расшифровка голосовых и видеосообщений (`Deepgram` `nova-3` или `OpenAiCompatible`; по умолчанию отключена) |
| `App__Translation__*` | Перевод сообщений (`DeepL` free/pro API, сохранение форматирования и кэш; по умолчанию отключён) |
| `App__Ai__*` | Endpoint для ИИ-компоновки и пересказа сообщений (по умолчанию отключён) |
| `App__AntiSpam__Enabled` | Локальный встроенный антиспам-фильтр для супергрупп (`True` по умолчанию) |
| `App__AccountDeletion__*` / `App__HistoryImport__Enabled` / `App__Takeout__*` | Настройки удаления аккаунтов (отсрочка 2FA и автоудаление), импорта истории и Takeout TTL |

#### Уведомления, почта, монетизация и портал
| Переменная | Описание |
|------------|----------|
| `TelegramBotSms__*` / `TwilioSms__*` / `VonageSms__*` | Доставка кодов входа через очередь RabbitMQ для бота (включена по умолчанию), Twilio или Vonage |
| `EmailSenderOptions__*` | Настройки SMTP для верификации email при входе и восстановления 2FA |
| `App__Push__Enabled` и `App__Push__(Fcm\|Apns\|WebPush\|Hms\|Wns\|Internal)__*` | Провайдеры push-уведомлений (по умолчанию отключены) |
| `Premium__Currency` / `Premium__SpeedLimit__*` | Валюта тарифов Premium (`RUB` по умолчанию) и лимит скорости передачи файлов без Premium |
| `App__Stripe__PublishableKey` / `SecretKey` | Опциональные ключи Stripe для оплаты картой (Stars / Premium) |
| `Portal__*` | Порт хоста `MyPortal` (`20880`), публичный домен, брендинг, ключ шифрования и список MTProto-серверов |

---

### Портал разработчика (`MyPortal`) и `api_id` / `api_hash`

`my-portal` (`MyTelegram.MyPortal`) — самохостируемый аналог `my.telegram.org`, слушающий локально на `127.0.0.1:${Portal__HostPort:-20880}`. Разместите его за HTTPS reverse-прокси (nginx / Caddy) на домене `Portal__PublicDomain`.

Возможности:
- Авторизация по номеру телефона с кодом, приходящим в аккаунт Testgram
- Создание и управление приложениями разработчика (`api_id` / `api_hash`)
- Загрузка per-app учётных данных **FCM** (service account JSON) и **WNS**
- Веб-интерфейс удаления аккаунта (`/delete` / `/deactivate`)

`data-seeder` автоматически добавляет встроенные официальные клиентские приложения (`ApiAppDataSeeder`). При включённой опции `App__ApiApps__StrictValidation=true` (по умолчанию) сторонние MTProto-клиенты (Telethon, TDLib и др.) должны использовать `api_id` / `api_hash`, созданные в `my-portal`.

---

### Настройка голосовых, видео-, групповых звонков и трансляций

Вся инфраструктура звонков и трансляций **уже встроена** в `docker-compose.yml` — устанавливать Coturn на хост не требуется:

- **`coturn`**: STUN/TURN-сервер с **эфемерными TURN REST учётными данными** (`--use-auth-secret`, генерируются из `App__WebRtcConnections__0__AuthSecret`).
- **`sfu`**: Go dual-stack IPv4+IPv6 WebRTC SFU для групповых и конференц-звонков (камера, демонстрация экрана, simulcast, кэш RTCP NACK, запись в Ogg/Opus).
- **`reflector`**: Go UDP (+ опционально RFC 4571 TCP) релей для звонков 1:1.
- **`rtmp-server`**: MediaMTX RTMP-инжест + HLS-сервер для трансляций в групповых звонках и live-историй.

Настройте звонки и трансляции в `.env`:

```bash
# STUN/TURN (Coturn с эфемерной TURN REST авторизацией — ОБЯЗАТЕЛЬНО для звонков)
App__WebRtcConnections__0__Ip=YOUR_SERVER_IP
App__WebRtcConnections__0__Ipv6=
App__WebRtcConnections__0__Port=3478
App__WebRtcConnections__0__Turn=True
App__WebRtcConnections__0__Stun=True
App__WebRtcConnections__0__UserName=testgram
App__WebRtcConnections__0__Password=CHANGE_ME
# Сгенерировать командой: openssl rand -hex 32
App__WebRtcConnections__0__AuthSecret=CHANGE_ME_TURN_REST_SECRET

# SFU для групповых звонков
App__GroupCallSfu__Url=http://sfu:8090
App__GroupCallSfu__UdpPort=32000
App__GroupCallSfu__PublicIp=YOUR_SERVER_IP
App__GroupCallSfu__PublicIpv6=

# Рефлектор для звонков 1:1
App__CallReflectors__0__Ip=YOUR_SERVER_IP
App__CallReflectors__0__Ipv6=
App__CallReflectors__0__Port=599
App__CallReflectors__0__TcpPort=599
App__CallReflectors__0__Id=2574219217251
App__CallReflectors__0__Tcp=False
# Укажите ":599" (и Tcp=True выше), чтобы включить RFC 4571 TCP-релей
REFLECTOR_TCP_ADDR=

# RTMP / HLS (трансляции в групповых звонках и live-истории)
App__RtmpStreamUrl=rtmp://YOUR_SERVER_IP:1935/live
App__RtmpHlsUrl=http://rtmp-server:8888/live
RTMP_PORT=1935
RTMP_HLS_PORT=8888
```

Откройте необходимые порты в фаерволе:
- **Gateway (MTProto)**: `20443`, `20543`, `20643`, `20644` (TCP), `30443`, `30444` (HTTP/WS при использовании веб-клиентов)
- **Coturn (STUN/TURN)**: `3478/tcp`, `3478/udp`, `3479/tcp`, `3479/udp`, `49152-49172/udp`
- **SFU (групповые звонки)**: `32000/udp`
- **Reflector (звонки 1:1)**: `599/udp` (и `599/tcp`, если включён TCP-релей)
- **RTMP (трансляции)**: `1935/tcp`

Индексы звонков в MongoDB создаются автоматически при первом старте контейнером `data-seeder`. Для ручного запуска:

```bash
cd scripts && ./setup_call_indexes.sh
```

Подробная инструкция и описание архитектуры — в [docs/CALLS_SETUP.ru.md](docs/CALLS_SETUP.ru.md) ([English](docs/CALLS_SETUP.md)).

---

## Решение проблем (Troubleshooting)

### Клиенты получают `ConnectionRefusedError` (нет подключения к серверу)

Если клиенты не могут подключиться с ошибкой `ConnectionRefusedError`, хотя сам хост доступен, скорее всего шлюз не слушает порт **20443** (DC1).

**Причина:** переменная `App__Servers__0__Enabled` не задана или закомментирована в `.env`. Поскольку `docker-compose.yml` передаёт её в `gateway-server`, пустое значение может исключить сервер 0 из конфигурации.

**Решение:** убедитесь, что в `.env` есть активная строка:

```bash
App__Servers__0__Enabled=True
```

Пересоздайте шлюз и убедитесь, что он слушает `20443`:

```bash
cd docker/compose
docker compose -p mytelegram up -d --force-recreate gateway-server
docker compose -p mytelegram logs gateway-server | grep 20443
```

### `file-server` спамит `Bucket name cannot be empty` / не грузятся медиа

Если в логах `file-server` появляется `Minio.Exceptions.InvalidBucketNameException: Bucket name cannot be empty`, убедитесь, что в `.env` указаны активные строки:

```bash
Minio__BucketName=tg-files
Minio__CreateBucketIfNotExists=True
```

Затем пересоздайте `file-server`:

```bash
cd docker/compose
docker compose -p mytelegram up -d --force-recreate file-server
```

### `file-server` спамит `NullReferenceException` в `MinioStoringHelper.GetAsync` / загрузки зависают

Встроенный в сторонний образ `mytelegram-file-server` MinIO .NET SDK падает с `NullReferenceException`, когда MinIO возвращает `416 Range Not Satisfiable` на последнем чанке скачивания. В стеке трафик `file-server` идёт через **`minio-proxy`** (лёгкий nginx-прокси, переписывающий `416` в пустой `200`, включён по умолчанию через `Minio__FileServerEndpoint=minio-proxy:9000`).

Если вы видите эту ошибку, проверьте, что `minio-proxy` запущен, и пересоздайте `file-server`:

```bash
cd docker/compose
docker compose -p mytelegram up -d minio-proxy
docker compose -p mytelegram up -d --force-recreate file-server
```

### Медиа зависают или клиенты получают `-404` после долгого офлайна (временные ключи PFS)

Android-клиенты привязывают временные ключи авторизации на 24 часа. Держите `App__TempAuthKeyExpirationMinutes=1500` (25 часов), чтобы клиент успевал обновлять ключ до того, как `session-server` удалит его из кэша. Учтите, что `session-server` хранит временные ключи PFS в памяти, поэтому перезапуск `session-server` сбрасывает активные временные ключи до повторного рукопожатия клиентов.

### Скачивание медиа падает с `FILE_REFERENCE_EXPIRED` / `FILE_REFERENCE_INVALID`

Проверьте значение `App__FileReferences__Mode` в `.env`. Сначала всегда выкатывайте режим `LogOnly`, проверьте логи на наличие путей с некорректными ссылками, и только затем переходите на `Enforce`.

### `coturn` не запускается при `docker compose up`

`docker-compose.yml` требует непустого значения `App__WebRtcConnections__0__AuthSecret`. Сгенерируйте его командой `openssl rand -hex 32` и добавьте в `.env`.

---

## Сборка Docker-образов и запуск тестов

### Запуск unit- и интеграционных тестов (`.NET 10`)

```bash
dotnet test source/MyTelegram.slnx
```

### Сборка всех Docker-образов

```bash
# Linux amd64 (собирает command-server, query-server, sms-sender, gateway-server,
# auth-server, data-seeder, sfu, reflector и my-portal)
cd build/docker && ./build-all-amd64.sh

# Linux arm64 (дополнительно запустите ./11.build-my-portal.sh, если нужен my-portal на arm64)
cd build/docker && ./build-all-arm64.sh
```

Отдельные скрипты сборки в `build/docker/`:
- `1.build-messenger-command-server.sh`
- `2.build-messenger-query-server.sh`
- `4.build-sms-sender.sh`
- `5.build-gateway-server.sh`
- `6.build-auth-server.sh`
- `7.build-data-seeder.sh`
- `8.build-sfu.sh`
- `9.build-reflector.sh`
- `10.build-session-server-patched.sh` (патчит vendor-образ `session-server` 1.49.237 для разрешённых ботам методов; используется в `docker/compose/docker-compose.override.yml`)
- `11.build-my-portal.sh`

---

## Клиенты

| Платформа | Репозиторий |
|-----------|-------------|
| Android | https://github.com/glebxdlolreal/testgram-android |
| Desktop (TDesktop) | https://github.com/glebxdlolreal/testgram-tdesktop |
| iOS | https://github.com/loyldg/mytelegram-iOS |
| WebK | https://github.com/loyldg/mytelegram-webk |
| WebA | https://github.com/loyldg/mytelegram-weba |

### Настройка клиентов
1. Клонируйте исходный код нужного клиента.
2. Найдите `YOUR_SERVER_IP` по всем файлам и замените на IP-адрес вашего сервера.
3. Благодаря универсальному транскодингу слоёв **Layers 2–237** в `GatewayServer` с бэкендом Layer 237 работают как старые, так и новые клиенты. Если клиент использует собственный `api_id` / `api_hash`, зарегистрируйте его в `my-portal` (либо временно отключите `App__ApiApps__StrictValidation=false` для локального тестирования).

---

## Бот верификации

В репозиторий входит Telegram-бот доставки кодов входа (`bot/bot.py`), который получает коды из долговечной очереди RabbitMQ (`telegram-bot-codes`, без открытия входящего HTTP-порта) и отправляет их пользователям, привязавшим номер через `/start`.

Возможности:
- `RABBITMQ_URL=AUTO` автоматически определяет IP контейнера `mytelegram-rabbitmq-1` через `docker inspect` и заново переразрешает его при переподключении
- Одновременный запуск нескольких ботов (`BOT_TOKEN`, `BOT_TOKEN1`, `BOT_TOKEN2`, ...)
- Настраиваемый лимит привязанных номеров (`MAX_NUMBERS`, по умолчанию `2`), регулярное выражение формата E.164 (`ALLOWED_PHONE_REGEX`) и опциональный SOCKS5/HTTP `PROXY_URL`

```bash
cd bot
cp .env.example .env
# Укажите BOT_TOKEN(ы), учётные данные RabbitMQ и при необходимости PROXY_URL
python3 bot.py
```

---

## Руководства администратора и сидеры контента

Все shell-скрипты в `scripts/` автоматически определяют имя запущенного проекта Docker Compose через `scripts/compose-helper.sh`.

### Выдать Stars пользователю

```bash
cd scripts && ./give-stars.sh <user_id> <stars_amount>
# Пример: ./give-stars.sh 2010001 1000
```

Скрипт обновляет `star-balances` и записывает транзакцию в `star-transactions`. Ручной вариант через `mongosh tg`:

```js
// 1. Пополнить баланс
db['star-balances'].updateOne(
  { UserId: NumberLong('USER_ID') },
  { $inc: { Balance: NumberLong('1000') } },
  { upsert: true }
);

// 2. Записать транзакцию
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

> Найти `USER_ID` пользователя можно через `db['eventflow-userreadmodel'].find({ UserName: 'username' })`.

### Star Gifts, апгрейды и чат-темы подарков

Засеять набор тестовых подарков и вариантов апгрейда (модели, фоны, узоры):

```bash
cd scripts && ./init-star-gifts.sh
```

Выпустить чат-тему для **всех** существующих и будущих уникальных подарков (NFT) указанного `GiftId`:

```bash
cd scripts && ./release-gift-theme.sh <gift_id> <center_color> [edge_color] [pattern_color] [text_color]
# Пример: ./release-gift-theme.sh 900 0x3390ec 0x6fb1f6 0x8ac5f8 0xffffff
```

Ручное добавление подарка или атрибутов апгрейда (`mongosh tg`):

```js
// Добавить подарок в каталог
db['star-gifts'].insertOne({
  GiftId: NumberLong('1001'),
  Stars: NumberLong('50'),
  ConvertStars: NumberLong('40'),
  UpgradeStars: NumberLong('1000'),   // null/0 = нельзя улучшить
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

// Добавить атрибуты апгрейда (model / backdrop / pattern) в star-gift-upgrade-config
db['star-gift-upgrade-config'].insertMany([
  {
    Type: 'model',
    Name: 'Rare Model',
    RarityPermille: 100,              // вес из 1000 (чем больше — тем чаще выпадает)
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

### Коллекционные NFT-username (Fragment)

Засеять тестовые коллекционные предметы (`fragment_collectibles`):

```bash
cd scripts && ./init-fragment-nft.sh
```

Назначить или отозвать коллекционный username для пользователя, бота или канала/супергруппы:

```bash
cd scripts
./assign-nft-username.sh <user_id> <nft_username>
./assign-nft-username.sh --channel <channel_id> <nft_username>
./assign-nft-username.sh --revoke <user_id> <nft_username>
```

`messenger-command-server` подхватывает ожидающие назначения за несколько секунд и привязывает их через агрегат пира (изначально имя выключено, пока владелец не активирует его через `account.toggleUsername` / `channels.toggleUsername` / `bots.toggleUsername`; порядок задаётся через `reorderUsernames`).

Ручное добавление коллекционного предмета (`mongosh tg`):

```js
db.fragment_collectibles.insertOne({
  _id: 'fragment-username-myusername',
  type: 'username',             // "username" или "phone"
  username: 'myusername',
  phone: null,                  // обязателен при type="phone"
  purchase_date: Math.floor(Date.now() / 1000),
  currency: 'USD',
  amount: 14500,                // 145.00 USD
  crypto_currency: 'TON',
  crypto_amount: NumberLong('50000000000'),
  url: 'https://fragment.com/username/myusername'
});
```

### Сидеры контента и медиа

Официальные медиа-ассеты Telegram (реакции, стикеры, категории эмодзи, обои и др.) загружаются динамически из MongoDB и MinIO — генерация C#-кода и пересборка образов после импорта не требуются.

Пример — сидинг анимаций реакций:

```bash
cd scripts

# 1. Скачать файлы реакций из Telegram (~50 МБ)
TG_API_ID=your_api_id \
TG_API_HASH=your_api_hash \
TG_PHONE=+1234567890 \
python3 seed_reactions.py --download

# 2. Импортировать в MinIO + MongoDB (коллекция 'reactions')
MONGO_URL=mongodb://localhost:27017 \
MINIO_ENDPOINT=localhost:9000 \
MINIO_ACCESS_KEY=your_key \
MINIO_SECRET_KEY=your_secret \
python3 seed_reactions.py --import
```

Другие поддерживаемые сидеры и утилиты в `scripts/`:

| Скрипт | Назначение |
|--------|------------|
| `seed_reactions.py` | Анимированные реакции на сообщения (коллекция `reactions` + MinIO) |
| `seed_effects.py` | Эффекты сообщений (`messages.getAvailableEffects`) |
| `seed_stickers.py` и `seed_sticker_set_flags.py` | Наборы стикеров, маски, кастомные эмодзи и флаги трендов |
| `seed_emoji_categories.py` | Категории эмодзи и набор иконок `EmojiCategories` |
| `seed_emoji_keywords.py` | Локализованные ключевые слова для поиска эмодзи |
| `seed_emoji_sounds.py` | Звуки при нажатии на анимированные эмодзи (`emojies_sounds`) |
| `seed_default_emoji_lists.py` | Подборки кастомных эмодзи для аватаров профиля/групп и фонов |
| `seed_wallpapers.py` и `init-wallpapers-themes.sh` | Официальный каталог обоев (включая файлы изображений/паттернов) и темы |
| `seed_premium_promo.py` | Промо-видео и медиа для Telegram Premium |
| `import_all_telegram_langpacks.py` | Импорт языковых пакетов Telegram |
| `setup_search_indexes.sh` / `setup_call_indexes.sh` | Ручное создание поисковых и звонковых индексов MongoDB |
| `refund-giveaway.sh` | Административный возврат средств за розыгрыш в канале |

---

## Документация

- [docs/CALLS_SETUP.ru.md](docs/CALLS_SETUP.ru.md) ([English](docs/CALLS_SETUP.md)) — Настройка голосовых, видео- и групповых звонков, SFU, рефлектора и RTMP/HLS
- [docs/native-antispam.md](docs/native-antispam.md) — Правила, метрики и миграция Channel Pts для встроенного антиспама супергрупп
- [docs/development-reference.md](docs/development-reference.md) — Подробные заметки по протоколу, каталог коллекций MongoDB и отладка
- [AGENTS.md](AGENTS.md) — Руководство разработчика и инженерные правила проекта

---

## Поддержка Testgram

Если Testgram оказался вам полезен, пожалуйста, поставьте проекту ⭐️.

## Обратная связь

- Связаться с автором: https://t.me/glebxdlol
- Канал Testgram: https://t.me/testgramrofl
- Группа обсуждений: https://t.me/+etFTfnAPU7Q1M2Ri
