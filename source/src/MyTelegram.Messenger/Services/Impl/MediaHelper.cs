using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Photo;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Messenger.Services.Dice;
using MyTelegram.Messenger.Services.Gifs;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.WebPages;

namespace MyTelegram.Messenger.Services.Impl;

public class MediaHelper(
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ICacheManager<UserCacheItem> cacheManager,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IObjectMapper objectMapper,
    ICommandBus commandBus,
    ILogger<MediaHelper> logger,
    IFileReferenceHelper fileReferenceHelper,
    IMongoDatabase mongoDatabase,
    IStoryAccessService storyAccessService,
    IWebPageScraperService? webPageScraperService = null,
    IGifTranscodeService? gifTranscodeService = null,
    IIdGenerator? idGenerator = null)
    : IMediaHelper, ITransientDependency
{
    public MessageType GeMessageType(IMessageMedia? media)
    {
        if (media == null)
        {
            return MessageType.Text;
        }

        return media switch
        {
            TMessageMediaContact => MessageType.Contacts,
            TMessageMediaDice => MessageType.Game,
            TMessageMediaDocument docMedia => ClassifyDocumentMedia(docMedia),
            TMessageMediaEmpty => MessageType.Text,
            TMessageMediaGame => MessageType.Game,
            TMessageMediaGeo => MessageType.Geo,
            TMessageMediaGeoLive => MessageType.Geo,
            TMessageMediaGiveaway => MessageType.Text,
            TMessageMediaGiveawayResults => MessageType.Text,
            TMessageMediaInvoice => MessageType.Invoice,
            TMessageMediaPaidMedia paidMedia => ClassifyPaidMedia(paidMedia),
            TMessageMediaPhoto => MessageType.Photo,
            TMessageMediaPoll => MessageType.Poll,
            TMessageMediaWidget => MessageType.Text,
            TMessageMediaStory => MessageType.Text,
            TMessageMediaToDo => MessageType.Todo,
            TMessageMediaUnsupported => MessageType.Text,
            TMessageMediaVenue => MessageType.Geo,
            TMessageMediaVideoStream => MessageType.Video,
            TMessageMediaWebPage => MessageType.Url,
            _ => throw new ArgumentOutOfRangeException(nameof(media))
        };
    }

    internal static MessageType ClassifyDocumentMedia(TMessageMediaDocument docMedia)
    {
        var doc = docMedia.Document as TDocument;
        var attributes = doc?.Attributes;
        var mimeType = doc?.MimeType;

        var isSticker = false;
        var isAnimated = false;
        var isVoice = docMedia.Voice;
        var isRoundVideo = docMedia.Round;
        var isVideo = docMedia.Video;
        var isAudio = false;

        if (attributes != null)
        {
            foreach (var attr in attributes)
            {
                switch (attr)
                {
                    case TDocumentAttributeSticker:
                    case TDocumentAttributeCustomEmoji:
                        isSticker = true;
                        break;
                    case TDocumentAttributeAnimated:
                        isAnimated = true;
                        break;
                    case TDocumentAttributeAudio audio:
                        if (audio.Voice)
                        {
                            isVoice = true;
                        }
                        else
                        {
                            isAudio = true;
                        }
                        break;
                    case TDocumentAttributeVideo video:
                        if (video.RoundMessage)
                        {
                            isRoundVideo = true;
                        }
                        else
                        {
                            isVideo = true;
                        }
                        break;
                }
            }
        }

        // Stickers (including animated/video stickers) stay Documents, never Gif or Video.
        if (isSticker)
        {
            return MessageType.Document;
        }

        // GIFs in Telegram are silent MP4s with both documentAttributeAnimated and documentAttributeVideo,
        // so animated takes precedence over plain video.
        if (isAnimated || (!isRoundVideo && !isVoice &&
                           string.Equals(mimeType, "image/gif", StringComparison.OrdinalIgnoreCase)))
        {
            return MessageType.Gif;
        }

        if (isVoice)
        {
            return MessageType.Voice;
        }

        if (isRoundVideo || isVideo ||
            (!string.IsNullOrWhiteSpace(mimeType) &&
             mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
        {
            return MessageType.Video;
        }

        if (isAudio ||
            (!string.IsNullOrWhiteSpace(mimeType) &&
             mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)))
        {
            return MessageType.Music;
        }

        return MessageType.Document;
    }

    private MessageType ClassifyPaidMedia(TMessageMediaPaidMedia paidMedia)
    {
        var items = paidMedia.ExtendedMedia;
        if (items == null || items.Count == 0)
        {
            return MessageType.Photo;
        }

        var allVideo = true;
        foreach (var item in items)
        {
            var isVideoItem = item switch
            {
                TMessageExtendedMedia { Media: TMessageMediaDocument doc } =>
                    ClassifyDocumentMedia(doc) == MessageType.Video,
                TMessageExtendedMediaPreview { VideoDuration: not null } => true,
                _ => false
            };

            if (!isVideoItem)
            {
                allVideo = false;
                break;
            }
        }

        return allVideo ? MessageType.Video : MessageType.Photo;
    }

    public async Task<IEncryptedFile> SaveEncryptedFileAsync(long reqMsgId,
            IInputEncryptedFile encryptedFile)
    {
        var client = GrpcClientFactory.CreateMediaServiceClient(options.CurrentValue.FileServerGrpcServiceUrl);
        var r = await client
            .SaveEncryptedFileAsync(new SaveEncryptedFileRequest
            {
                EncryptedFile = ByteString.CopyFrom(encryptedFile.ToBytes()),
                ReqMsgId = reqMsgId
            }).ResponseAsync;

        return new TEncryptedFile
        {
            AccessHash = r.AccessHash,
            DcId = r.DcId,
            Id = r.Id,
            KeyFingerprint = r.KeyFingerprint,
            Size = r.Size
        };
    }

    public Task<IMessageMedia?> SaveMediaAsync(IInputMedia? media)
    {
        return SaveMediaCoreAsync(media, 0);
    }

    public Task<IMessageMedia?> SaveMediaAsync(IInputMedia? media, long selfUserId)
    {
        return SaveMediaCoreAsync(media, selfUserId);
    }

    public async Task CreatePhotoAsync(long userId, IPhoto photo, bool hasVideo, int size, bool isProfilePhoto)
    {

        switch (photo)
        {
            case TPhoto photo1:
                var command = new CreatePhotoCommand(PhotoId.Create(photo1.Id),
                    userId,
                    new PhotoItem(photo1.Id, photo1.AccessHash, photo1.FileReference, photo1.Date,
                        photo1.DcId,
                        size,
                        false,
                        hasVideo,
                        IsProfilePhoto: isProfilePhoto,
                        Sizes2: [.. photo1.Sizes],
                        VideoSizes2: photo1.VideoSizes?.ToList()
                    )
                );
                await commandBus.PublishAsync(command);
                break;
        }
    }

    private List<PhotoSize>? ToPhotoSize(TVector<IPhotoSize> photoSizes)
    {
        List<PhotoSize>? sizes = null;
        foreach (var photoSize in photoSizes)
        {
            switch (photoSize)
            {
                case TPhotoSize photoSize1:
                    sizes ??= [];
                    sizes.Add(new PhotoSize(photoSize1.W, photoSize1.H, photoSize1.Size, photoSize1.Type));
                    break;
            }
        }

        return sizes;
    }

    private List<VideoSize>? ToVideoSizes(TVector<IVideoSize>? videoSizes)
    {
        List<VideoSize>? sizes = null;
        foreach (var videoSize in videoSizes ?? [])
        {
            switch (videoSize)
            {
                case TVideoSize videoSize1:
                    sizes ??= [];
                    sizes.Add(new VideoSize(videoSize1.W, videoSize1.H, videoSize1.Size, videoSize1.Type, videoSize1.VideoStartTs ?? 0));
                    break;
            }
        }

        return sizes;
    }

    public async Task<SavePhotoResult> SavePhotoToFileServerAsync(long reqMsgId,
        long userId,
        long fileId,
        bool hasVideo,
        double? videoStartTs,
        int parts,
        string? name,
        string? md5,
        IVideoSize? videoEmojiMarkup = null,
        bool isProfilePhoto = false)
    {
        var client = GrpcClientFactory.CreateMediaServiceClient(options.CurrentValue.FileServerGrpcServiceUrl);

        var r = await client.SavePhotoAsync(new SavePhotoRequest
        {
            UserId = userId,
            FileId = fileId,
            HasVideo = hasVideo,
            Md5 = md5 ?? string.Empty,
            Name = name ?? string.Empty,
            Parts = parts,
            ReqMsgId = reqMsgId,
            VideoStartTs = videoStartTs ?? 0,
            VideoEmojiMarkup = videoEmojiMarkup == null ? ByteString.Empty : ByteString.CopyFrom(videoEmojiMarkup.ToBytes()),
            IsProfilePhoto = isProfilePhoto
        }).ResponseAsync;

        var photo = r.Photo.Memory.ToTObject<IPhoto>();
        return new SavePhotoResult(r.PhotoId, photo, (int)r.Size);
    }

    public async Task<SavePhotoResult> SavePhotoAsync(long reqMsgId,
        long userId,
        long fileId,
        bool hasVideo,
        double? videoStartTs,
        int parts,
        string? name,
        string? md5,
        IVideoSize? videoEmojiMarkup = null,
        bool isProfilePhoto = false,
        long? photoOwnerUserId = null)
    {
        var r = await SavePhotoToFileServerAsync(reqMsgId, userId, fileId, hasVideo, videoStartTs, parts, name, md5,
            videoEmojiMarkup, isProfilePhoto);
        await CreatePhotoAsync(photoOwnerUserId ?? userId, r.Photo, hasVideo, r.Size, isProfilePhoto);

        return r;
    }

    private async Task<TMessageMediaContact> CreateMediaContactAsync(TInputMediaContact inputMediaContact)
    {
        var normalizedPhone = ContactPhoneHelper.NormalizePhone(inputMediaContact.PhoneNumber);
        long resolvedUserId = 0;
        if (!string.IsNullOrEmpty(normalizedPhone))
        {
            var cachedUserItem = await cacheManager.GetAsync(UserCacheItem.GetCacheKey(normalizedPhone));
            if (cachedUserItem is { UserId: > 0 })
            {
                resolvedUserId = cachedUserItem.UserId;
            }
            else
            {
                var userReadModel = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(normalizedPhone));
                if (userReadModel != null && userReadModel.IsDeleted != true && !userReadModel.Bot &&
                    !PeerKindHelper.IsSystemUserId(userReadModel.UserId))
                {
                    resolvedUserId = userReadModel.UserId;
                }
            }
        }

        return new TMessageMediaContact
        {
            FirstName = inputMediaContact.FirstName,
            LastName = inputMediaContact.LastName ?? string.Empty,
            PhoneNumber = inputMediaContact.PhoneNumber?.Replace(" ", string.Empty) ?? string.Empty,
            Vcard = inputMediaContact.Vcard ?? string.Empty,
            UserId = resolvedUserId
        };
    }

    /// <summary>
    /// Rolls a <a href="https://corefork.telegram.org/api/dice">dice</a>. The value is the server's, and
    /// only the server's: <c>inputMediaDice</c> carries nothing but the emoji, and an emoji the server never
    /// advertised in <c>emojies_send_dice</c> is refused — accepting an arbitrary one produces a
    /// <c>messageMediaDice</c> for which no client can resolve a sticker set, an empty bubble that never
    /// resolves and logs nothing.
    /// </summary>
    private static IMessageMedia CreateMediaDice(TInputMediaDice inputMediaDice)
    {
        return new TMessageMediaDice
        {
            Emoticon = inputMediaDice.Emoticon,
            Value = DiceEmojiHelper.Roll(inputMediaDice.Emoticon)
        };
    }

    private IMessageMedia CreateMediaGeoLive(TInputMediaGeoLive inputMediaGeoLive)
    {
        // Reject out-of-range period/heading/proximity before anything is stored, matching the
        // server-side limits TDLib enforces (Location.cpp process_live_location).
        GeoLiveHelper.Validate(inputMediaGeoLive, forEdit: false);

        IGeoPoint geo = new TGeoPointEmpty();
        if (inputMediaGeoLive.GeoPoint is TInputGeoPoint inputGeoPoint1)
        {
            geo = new TGeoPoint
            {
                AccuracyRadius = inputGeoPoint1.AccuracyRadius,
                Lat = inputGeoPoint1.Lat,
                Long = inputGeoPoint1.Long,
                AccessHash = Random.Shared.NextInt64()
            };
        }

        // The receiving messageMediaGeoLive has no "stopped" flag: a client decides the location is
        // over when date + period is in the past. A location that is somehow already stopped when it
        // is first sent therefore gets the smallest period that expires immediately.
        // See https://corefork.telegram.org/api/live-location
        var period = inputMediaGeoLive.Stopped
            ? 1
            : inputMediaGeoLive.Period ?? 0;

        return new TMessageMediaGeoLive
        {
            Heading = GeoLiveHelper.NormalizeHeading(inputMediaGeoLive.Heading),
            Period = period,
            ProximityNotificationRadius = inputMediaGeoLive.ProximityNotificationRadius,
            Geo = geo
        };
    }

    private IMessageMedia CreateMediaGeoPoint(TInputMediaGeoPoint inputMediaGeoPoint)
    {
        switch (inputMediaGeoPoint.GeoPoint)
        {
            case TInputGeoPoint inputGeoPoint1:
                return new TMessageMediaGeo
                {
                    Geo = new TGeoPoint
                    {
                        AccuracyRadius = inputGeoPoint1.AccuracyRadius,
                        Lat = inputGeoPoint1.Lat,
                        Long = inputGeoPoint1.Long,
                        AccessHash = Random.Shared.NextInt64()
                    }
                };
        }

        return new TMessageMediaGeo
        {
            Geo = new TGeoPointEmpty()
        };
    }

    private async Task<IMessageMedia> CreateLivePhotoAsync(IInputMedia still, IInputDocument? clip, long userId)
    {
        if (clip is not TInputDocument { Id: > 0, AccessHash: not 0 } video)
        {
            RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
            return null!;
        }

        var stored = await mongoDatabase.GetCollection<DocumentReadModel>("eventflow-documentreadmodel")
            .Find(d => d.DocumentId == video.Id && d.AccessHash == video.AccessHash).FirstOrDefaultAsync();
        if (stored == null) RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
        var document = objectMapper.Map<IDocumentReadModel, TDocument>(stored!);
        if (document.Attributes?.OfType<TDocumentAttributeVideo>().Any(a => !a.RoundMessage) != true)
            RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();

        // The external file server only needs the still image. Keep the validated clip on our side.
        var result = await CreateMediaOnFileServerAsync(still, userId) as TMessageMediaPhoto;
        if (result?.Photo is not TPhoto) RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
        result!.Video = document;
        result.LivePhoto = true;
        return result;
    }

    private async Task<IMessageMedia> CreateMediaOnFileServerAsync(IInputMedia media, long userId)
    {
        var result = await ResolveFileMediaAsync(media, userId);
        if (result is TMessageMediaDocument document)
        {
            var (spoiler, ttl, timestamp, cover) = media switch
            {
                TInputMediaDocument d => (d.Spoiler, d.TtlSeconds, d.VideoTimestamp, d.VideoCover),
                TInputMediaUploadedDocument d => (d.Spoiler, d.TtlSeconds, d.VideoTimestamp, d.VideoCover),
                TInputMediaDocumentExternal d => (d.Spoiler, d.TtlSeconds, d.VideoTimestamp, d.VideoCover),
                _ => default
            };

            document.Spoiler |= spoiler;
            document.TtlSeconds ??= ttl;
            document.VideoTimestamp ??= timestamp;
            if (cover is TInputPhoto requested &&
                (document.VideoCover is not TPhoto current || current.Id != requested.Id))
            {
                var resolved = await ResolveFileMediaAsync(new TInputMediaPhoto { Id = requested }, userId);
                if (resolved is TMessageMediaPhoto { Photo: TPhoto photo } && photo.Id == requested.Id)
                {
                    document.VideoCover = photo;
                }
                else
                {
                    RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
                }
            }
        }
        else if (result is TMessageMediaPhoto photo)
        {
            var (spoiler, ttl) = media switch
            {
                TInputMediaPhoto p => (p.Spoiler, p.TtlSeconds),
                TInputMediaUploadedPhoto p => (p.Spoiler, p.TtlSeconds),
                TInputMediaPhotoExternal p => (p.Spoiler, p.TtlSeconds),
                _ => default
            };

            photo.Spoiler |= spoiler;
            photo.TtlSeconds ??= ttl;
        }

        return result;
    }

    private async Task<IMessageMedia> ResolveFileMediaAsync(IInputMedia media, long userId)
    {
        try
        {
            // Check if this is an existing document (from sticker pack)
            logger.LogInformation("CreateMediaOnFileServerAsync: media type = {Type}", media.GetType().Name);
            if (media is TInputMediaDocument inputMediaDocument && inputMediaDocument.Id is TInputDocument inputDoc && inputDoc.Id > 0)
            {
                var existingDoc = await mongoDatabase
                    .GetCollection<DocumentReadModel>("eventflow-documentreadmodel")
                    .Find(Builders<DocumentReadModel>.Filter.Eq(p => p.DocumentId, inputDoc.Id))
                    .FirstOrDefaultAsync();
                if (existingDoc != null)
                {
                    // Map through DocumentMapper. Building the TDocument by hand here used to drop
                    // every attribute except a synthesised sticker one, so re-sending an existing
                    // document lost its real attributes: a GIF arrived without
                    // documentAttributeAnimated and rendered as a plain video, a video lost its
                    // dimensions and duration, and every file lost its name. The mapper also carries
                    // the thumbnails and the date across.
                    var document = objectMapper.Map<IDocumentReadModel, TDocument>(existingDoc);
                    document.Thumbs ??= [];
                    document.VideoThumbs ??= [];
                    document.Attributes ??= [];

                    var name = existingDoc.Name ?? string.Empty;
                    var isTgs = name.EndsWith(".tgs", StringComparison.OrdinalIgnoreCase) ||
                                document.MimeType == "application/x-tgsticker";
                    var isWebp = name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ||
                                 document.MimeType == "image/webp";

                    if (isTgs)
                    {
                        document.MimeType = "application/x-tgsticker";
                        if (document.Thumbs.Count == 0)
                        {
                            document.Thumbs.Add(new TPhotoSize { Type = "m", W = 100, H = 100, Size = 0 });
                        }
                    }
                    else if (isWebp)
                    {
                        document.MimeType = "image/webp";
                    }

                    if ((isTgs || isWebp) && !document.Attributes.OfType<TDocumentAttributeSticker>().Any())
                    {
                        document.Attributes.Add(new TDocumentAttributeSticker
                        {
                            Alt = "",
                            Stickerset = new TInputStickerSetEmpty()
                        });
                    }

                    logger.LogInformation("CreateMediaOnFileServerAsync: found doc from MongoDB, name={Name}, mime={Mime}, isTgs={IsTgs}, isWebp={IsWebp}, attributes={Attributes}",
                        name, document.MimeType, isTgs, isWebp, document.Attributes.Count);

                    var attachment = new TMessageMediaDocument { Document = document };
                    var type = ClassifyDocumentMedia(attachment);
                    attachment.Voice = type == MessageType.Voice;
                    if (type == MessageType.Video &&
                        document.Attributes.OfType<TDocumentAttributeVideo>().FirstOrDefault() is { } video)
                    {
                        attachment.Round = video.RoundMessage;
                        attachment.Video = !video.RoundMessage;
                    }

                    return attachment;
                }
            }

            var client = GrpcClientFactory.CreateMediaServiceClient(options.CurrentValue.FileServerGrpcServiceUrl);
            var r = await client.SaveMediaAsync(BuildSaveMediaRequest(media, userId))
                .ResponseAsync;
            var result = r.Media.Memory.ToTObject<IMessageMedia>();

            // If .tgs, .webp or has sticker attribute - add sticker attributes
            if (result is TMessageMediaDocument { Document: TDocument doc })
            {
                var fileName = media is TInputMediaUploadedDocument uploaded ? 
                    string.Join(",", uploaded.Attributes.OfType<TDocumentAttributeFilename>().Select(a => a.FileName)) : "";
                var hasStickerAttr = doc.Attributes.OfType<TDocumentAttributeSticker>().Any();
                var hasUploadStickerAttr = media is TInputMediaUploadedDocument u && u.Attributes.OfType<TDocumentAttributeSticker>().Any();
                
                var isSticker = doc.MimeType == "application/x-tgsticker" ||
                                doc.MimeType == "image/webp" ||
                                hasStickerAttr ||
                                hasUploadStickerAttr ||
                                (media is TInputMediaUploadedDocument up && 
                                    (up.Attributes.OfType<TDocumentAttributeFilename>().Any(a => 
                                                                                
                                        a.FileName.EndsWith(".tgs", StringComparison.OrdinalIgnoreCase) || 
                                        a.FileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))));
                
                logger.LogInformation("SaveMedia: original mime={Mime}, fileName='{FileName}', hasStickerAttr={HasSticker}, hasUploadStickerAttr={HasUploadSticker}, isSticker={IsSticker}", 
                    doc.MimeType, fileName, hasStickerAttr, hasUploadStickerAttr, isSticker);
                
                if (isSticker)
                {
                    if (fileName.EndsWith(".tgs", StringComparison.OrdinalIgnoreCase))
                    {
                        doc.MimeType = "application/x-tgsticker";
                        if (doc.Thumbs == null || doc.Thumbs.Count == 0)
                        {
                            doc.Thumbs = [new TPhotoSize { Type = "m", W = 100, H = 100, Size = 0 }];
                            logger.LogDebug("Added placeholder thumbnail for tgs");
                        }
                    }
                    else if (fileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                    {
                        doc.MimeType = "image/webp";
                    }
                    if (!hasStickerAttr)
                    {
                        doc.Attributes = [.. doc.Attributes, new TDocumentAttributeSticker
                        {
                            Alt = "",
                            Stickerset = new TInputStickerSetEmpty()
                        }];
                        logger.LogDebug("Added sticker attribute");
                    }
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Save media failed");
            RpcErrors.RpcErrors400.FileIdInvalid.ThrowRpcError();
        }

        throw new InvalidOperationException();
    }

    internal static SaveMediaRequest BuildSaveMediaRequest(IInputMedia media, long userId) => new()
    {
        Media = ByteString.CopyFrom(media.ToBytes()),
        UserId = userId
    };

    private IMessageMedia CreateMediaPoll(TInputMediaPoll inputMediaPoll)
    {
        return new TMessageMediaPoll
        {
            Poll = inputMediaPoll.Poll,
            Results = new TPollResults()
        };
    }

    /// <summary>
    /// Resolves a story reference into <c>messageMediaStory</c>, so a story can be forwarded into a chat.
    /// <para>
    /// The story itself is inlined when it is still available; otherwise only the peer and id go out and
    /// the client renders an "expired story" placeholder.
    /// </para>
    /// </summary>
    private async Task<IMessageMedia> CreateMediaStoryAsync(TInputMediaStory inputMediaStory, long selfUserId)
    {
        var (ownerPeerId, ownerPeerType) = StoryHelper.ResolvePeer(inputMediaStory.Peer, selfUserId);

        var storyCollection = mongoDatabase.GetCollection<StoryDocument>("stories");
        var story = await storyCollection
            .Find(s => s.OwnerPeerId == ownerPeerId &&
                       s.OwnerPeerType == ownerPeerType &&
                       s.StoryId == inputMediaStory.Id &&
                       !s.Deleted)
            .FirstOrDefaultAsync();

        if (story != null)
        {
            if (selfUserId > 0)
            {
                if (ownerPeerType == StoryHelper.PeerTypeChannel)
                {
                    await storyAccessService.ResolveReadablePeerAsync(inputMediaStory.Peer, selfUserId);
                }
                else if (ownerPeerType == StoryHelper.PeerTypeUser)
                {
                    var viewerContext = await storyAccessService.GetViewerContextAsync(selfUserId, [ownerPeerId]);
                    if (!StoryHelper.CanViewStory(story, selfUserId, viewerContext))
                    {
                        RpcErrors.RpcErrors400.StoryIdInvalid.ThrowRpcError();
                    }
                }
            }

            if (story.NoForwards)
            {
                RpcErrors.RpcErrors400.ChatForwardsRestricted.ThrowRpcError();
            }
        }

        return new TMessageMediaStory
        {
            Peer = StoryHelper.CreatePeer(ownerPeerType, ownerPeerId),
            Id = inputMediaStory.Id,
            Story = story != null ? StoryHelper.ConvertToStoryItem(fileReferenceHelper, story) : null
        };
    }

    private IMessageMedia CreateMediaVenue(TInputMediaVenue inputMediaVenue)
    {
        TInputGeoPoint? inputGeoPoint = null;
        if (inputMediaVenue.GeoPoint is TInputGeoPoint geoPoint)
        {
            inputGeoPoint = geoPoint;
        }

        return new TMessageMediaVenue
        {
            Title = inputMediaVenue.Title,
            Address = inputMediaVenue.Address,
            Provider = inputMediaVenue.Provider,
            VenueId = inputMediaVenue.VenueId,
            VenueType = inputMediaVenue.VenueType,
            Geo = inputGeoPoint == null
                ? new TGeoPointEmpty()
                : new TGeoPoint
                {
                    AccuracyRadius = inputGeoPoint.AccuracyRadius,
                    Lat = inputGeoPoint.Lat,
                    Long = inputGeoPoint.Long
                }
        };
    }

    private async Task<IMessageMedia> CreateMediaWebPageAsync(TInputMediaWebPage inputMediaWebPage, long selfUserId)
    {
        if (string.IsNullOrWhiteSpace(inputMediaWebPage.Url))
        {
            if (inputMediaWebPage.Optional)
            {
                return new TMessageMediaEmpty();
            }

            RpcErrors.RpcErrors400.WebpageUrlInvalid.ThrowRpcError();
        }

        var normalizedUrl = webPageScraperService?.NormalizeUrl(inputMediaWebPage.Url);
        if (normalizedUrl == null)
        {
            if (inputMediaWebPage.Optional)
            {
                return new TMessageMediaEmpty();
            }

            if (webPageScraperService == null)
            {
                RpcErrors.RpcErrors400.WebpageNotFound.ThrowRpcError();
            }
            else
            {
                RpcErrors.RpcErrors400.WebpageUrlInvalid.ThrowRpcError();
            }
        }

        var webPage = await webPageScraperService!.GetWebPageAsync(normalizedUrl!, hash: 0, userId: selfUserId);
        if (webPage is not Schema.TWebPage)
        {
            if (inputMediaWebPage.Optional)
            {
                return new TMessageMediaEmpty();
            }

            RpcErrors.RpcErrors400.WebpageNotFound.ThrowRpcError();
        }

        return new TMessageMediaWebPage
        {
            ForceLargeMedia = inputMediaWebPage.ForceLargeMedia,
            ForceSmallMedia = !inputMediaWebPage.ForceLargeMedia && inputMediaWebPage.ForceSmallMedia,
            Manual = true,
            Webpage = webPage!
        };
    }

    private async Task<IMessageMedia?> SaveMediaCoreAsync(IInputMedia? media, long selfUserId)
    {
        switch (media)
        {
            case TInputMediaContact inputMediaContact:
                return await CreateMediaContactAsync(inputMediaContact);
            case TInputMediaDice inputMediaDice:
                return CreateMediaDice(inputMediaDice);
            case TInputMediaStakeDice:
                // The TON stake dice half of https://corefork.telegram.org/api/dice is not served here:
                // there is no wallet and no commit-reveal, and messages.getEmojiGameInfo answers
                // emojiGameUnavailable. Falling through to the default arm would answer sendMedia
                // successfully with no media at all; Android reacts to an error by re-reading the game info
                // and retrying with a fresh game_hash (SendMessagesHelper.sendMessage), so this has to be
                // an error rather than a silent success.
                RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();

                return null;
            case TInputMediaUploadedDocument upload when selfUserId > 0 && gifTranscodeService != null &&
                                                        GifDocumentHelper.NeedsServerPreview(upload):
                // The native file server fails while probing a video without a thumbnail. Assemble
                // the parts just once as a file, then publish the verified animation with its JPEG.
                var name = upload.Attributes.OfType<TDocumentAttributeFilename>().FirstOrDefault()?.FileName;
                var source = await UploadedVideo.AssembleAsync(this, upload.File, name ?? "animation.mp4", selfUserId);
                var animation = await gifTranscodeService.PublishUploadedMp4Async(selfUserId, source);
                if (animation == null)
                {
                    RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
                }

                return new TMessageMediaDocument
                {
                    Document = animation,
                    Spoiler = upload.Spoiler,
                    TtlSeconds = upload.TtlSeconds,
                    VideoTimestamp = upload.VideoTimestamp
                };
            case TInputMediaPhoto photo when photo.LivePhoto || photo.Video != null:
                return await CreateLivePhotoAsync(new TInputMediaPhoto
                {
                    Id = photo.Id, Spoiler = photo.Spoiler, TtlSeconds = photo.TtlSeconds
                }, photo.Video, selfUserId);
            case TInputMediaUploadedPhoto photo when photo.LivePhoto || photo.Video != null:
                return await CreateLivePhotoAsync(new TInputMediaUploadedPhoto
                {
                    File = photo.File, Stickers = photo.Stickers, Spoiler = photo.Spoiler, TtlSeconds = photo.TtlSeconds
                }, photo.Video, selfUserId);
            case TInputMediaDocument:
            case TInputMediaDocumentExternal:
            case TInputMediaPhoto:
            case TInputMediaPhotoExternal:
            case TInputMediaUploadedDocument:
            case TInputMediaUploadedPhoto:
                return await CreateMediaOnFileServerAsync(media, selfUserId);
            case TInputMediaPaidMedia inputMediaPaidMedia:
                return CreateMediaPaidMedia(inputMediaPaidMedia);
            case TInputMediaGame inputMediaGame:
                return await CreateMediaGameAsync(inputMediaGame, selfUserId);
            case TInputMediaInvoice inputMediaInvoice:
                return CreateMediaInvoice(inputMediaInvoice);
            case TInputMediaEmpty:
                return new TMessageMediaEmpty();
            case TInputMediaWidget widget:
                return await CreateMediaWidgetAsync(widget, selfUserId);
            case TInputMediaWidgetId widgetId:
                return await CreateMediaWidgetByIdAsync(widgetId, selfUserId);
            case TInputMediaGeoLive inputMediaGeoLive:
                return CreateMediaGeoLive(inputMediaGeoLive);
            case TInputMediaGeoPoint inputMediaGeoPoint:
                return CreateMediaGeoPoint(inputMediaGeoPoint);
            case TInputMediaPoll inputMediaPoll:
                return CreateMediaPoll(inputMediaPoll);
            case TInputMediaStory inputMediaStory:
                return await CreateMediaStoryAsync(inputMediaStory, selfUserId);
            case TInputMediaVenue inputMediaVenue:
                return CreateMediaVenue(inputMediaVenue);
            case TInputMediaWebPage inputMediaWebPage:
                return await CreateMediaWebPageAsync(inputMediaWebPage, selfUserId);
            case TInputMediaTodo inputMediaTodo:
                return CreateMediaTodo(inputMediaTodo);
            default:
                return null;
        }
    }

    private async Task<IMessageMedia> CreateMediaWidgetAsync(TInputMediaWidget widget, long selfUserId)
    {
        if (string.IsNullOrEmpty(widget.Html) || widget.Html.Contains('\0'))
        {
            WidgetExtraRpcErrors.InputMediaWidgetHtmlInvalid.ThrowRpcError();
        }

        if (widget.Width < 0 || (widget.Width != 0 && widget.Width < 200) ||
            widget.Height is < 0 or > 600 ||
            (widget.Height != 0 && widget.Height < 50))
        {
            WidgetExtraRpcErrors.InputMediaWidgetHtmlInvalid.ThrowRpcError();
        }

        if (widget.PublicData?.Contains('\0') == true || widget.ChatData?.Contains('\0') == true)
        {
            WidgetExtraRpcErrors.InputMediaWidgetDataInvalid.ThrowRpcError();
        }

        byte[] htmlBytes;
        try
        {
            htmlBytes = new UTF8Encoding(false, true).GetBytes(widget.Html);
        }
        catch (EncoderFallbackException)
        {
            WidgetExtraRpcErrors.InputMediaWidgetHtmlInvalid.ThrowRpcError();
            throw;
        }

        byte[]? publicDataBytes;
        byte[]? chatDataBytes;
        try
        {
            var strictUtf8 = new UTF8Encoding(false, true);
            publicDataBytes = string.IsNullOrEmpty(widget.PublicData) ? null : strictUtf8.GetBytes(widget.PublicData);
            chatDataBytes = string.IsNullOrEmpty(widget.ChatData) ? null : strictUtf8.GetBytes(widget.ChatData);
        }
        catch (EncoderFallbackException)
        {
            WidgetExtraRpcErrors.InputMediaWidgetDataInvalid.ThrowRpcError();
            throw;
        }

        if (publicDataBytes?.Length > 1024 || chatDataBytes?.Length > 1024)
        {
            WidgetExtraRpcErrors.InputMediaWidgetDataTooLarge.ThrowRpcError();
        }

        if (htmlBytes.Length > 32 * 1024)
        {
            WidgetExtraRpcErrors.InputMediaWidgetTooLarge.ThrowRpcError();
        }

        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(htmlBytes);
        }

        var payload = output.ToArray();
        if (payload.Length > 4 * 1024)
        {
            WidgetExtraRpcErrors.InputMediaWidgetTooLarge.ThrowRpcError();
        }

        long? publicDataHash = null;
        if (publicDataBytes != null)
        {
            var digest = SHA256.HashData(publicDataBytes);
            publicDataHash = BinaryPrimitives.ReadInt64LittleEndian(digest);
        }

        long? widgetId = null;
        if (widget.SharedWidget)
        {
            if (selfUserId <= 0)
            {
                WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
            }

            if (idGenerator == null)
            {
                WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
            }

            widgetId = await idGenerator!.NextLongIdAsync(IdType.BotWidgetId, selfUserId);
            await mongoDatabase.GetCollection<BsonDocument>("bot_shared_widgets").InsertOneAsync(new BsonDocument
            {
                ["_id"] = widgetId.Value,
                ["bot_user_id"] = selfUserId,
                ["payload"] = new BsonBinaryData(payload),
                ["width"] = widget.Width,
                ["height"] = widget.Height,
                ["can_query"] = widget.AllowQueries,
                ["public_data"] = publicDataBytes == null ? BsonNull.Value : widget.PublicData,
                ["public_data_hash"] = publicDataHash.HasValue ? new BsonInt64(publicDataHash.Value) : BsonNull.Value,
                ["created_at"] = DateTime.UtcNow
            });
        }

        return new TMessageMediaWidget
        {
            Width = widget.Width,
            Height = widget.Height,
            Payload = payload,
            CanQuery = widget.AllowQueries,
            PublicData = publicDataBytes == null ? null : widget.PublicData,
            PublicDataHash = publicDataHash,
            ChatData = chatDataBytes == null ? null : widget.ChatData,
            WidgetId = widgetId
        };
    }

    private async Task<IMessageMedia> CreateMediaWidgetByIdAsync(TInputMediaWidgetId input, long selfUserId)
    {
        if (input.WidgetId <= 0 || selfUserId <= 0)
        {
            WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
        }

        var document = await mongoDatabase.GetCollection<BsonDocument>("bot_shared_widgets")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", input.WidgetId) &
                  Builders<BsonDocument>.Filter.Eq("bot_user_id", selfUserId))
            .FirstOrDefaultAsync();
        if (document == null || !document.TryGetValue("payload", out var storedPayload) ||
            storedPayload is not BsonBinaryData)
        {
            WidgetExtraRpcErrors.WidgetIdInvalid.ThrowRpcError();
        }

        var binaryPayload = document!["payload"].AsBsonBinaryData;
        var publicData = document!.GetValue("public_data", BsonNull.Value);
        var publicDataHash = document.GetValue("public_data_hash", BsonNull.Value);
        return new TMessageMediaWidget
        {
            WidgetId = input.WidgetId,
            Payload = binaryPayload.Bytes,
            Width = document.GetValue("width", 0).ToInt32(),
            Height = document.GetValue("height", 0).ToInt32(),
            CanQuery = document.GetValue("can_query", false).ToBoolean(),
            PublicData = publicData.IsString ? publicData.AsString : null,
            PublicDataHash = publicDataHash.IsNumeric ? publicDataHash.ToInt64() : null,
            ChatData = string.IsNullOrEmpty(input.ChatData) ? null : input.ChatData
        };
    }

    private async Task<IMessageMedia> CreateMediaGameAsync(TInputMediaGame inputMediaGame, long selfUserId)
    {
        var collection = mongoDatabase.GetCollection<BsonDocument>("bot_games");
        BsonDocument? doc = null;

        switch (inputMediaGame.Id)
        {
            case TInputGameShortName shortName:
            {
                if (string.IsNullOrWhiteSpace(shortName.ShortName))
                {
                    RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
                }

                long botId = shortName.BotId switch
                {
                    TInputUserSelf => selfUserId,
                    TInputUser u => u.UserId,
                    TInputUserFromMessage ufm => ufm.UserId,
                    _ => 0
                };
                if (botId <= 0)
                {
                    RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
                }

                doc = await collection.Find(Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq("bot_id", botId),
                        Builders<BsonDocument>.Filter.Eq("short_name", shortName.ShortName)))
                    .FirstOrDefaultAsync();
                break;
            }

            case TInputGameID gameId:
            {
                doc = await collection.Find(Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq("id", gameId.Id),
                        Builders<BsonDocument>.Filter.Eq("access_hash", gameId.AccessHash)))
                    .FirstOrDefaultAsync();
                break;
            }
        }

        if (doc == null)
        {
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
        }

        var id = ReadInt64(doc!, "id");
        var accessHash = ReadInt64(doc!, "access_hash");
        var shortNameStr = doc!.TryGetValue("short_name", out var sn) && sn.IsString ? sn.AsString : string.Empty;
        var title = doc.TryGetValue("title", out var t) && t.IsString ? t.AsString : shortNameStr;
        var description = doc.TryGetValue("description", out var d) && d.IsString ? d.AsString : string.Empty;

        IPhoto photo = new TPhotoEmpty { Id = 0 };
        if (doc.TryGetValue("photo", out var photoVal) && photoVal.BsonType == BsonType.Binary &&
            photoVal.AsBsonBinaryData.Bytes.Length > 0)
        {
            var buf = new ReadOnlyMemory<byte>(photoVal.AsBsonBinaryData.Bytes);
            photo = buf.Read<IPhoto>();
        }

        IDocument? document = null;
        if (doc.TryGetValue("document", out var docVal) && docVal.BsonType == BsonType.Binary &&
            docVal.AsBsonBinaryData.Bytes.Length > 0)
        {
            var buf = new ReadOnlyMemory<byte>(docVal.AsBsonBinaryData.Bytes);
            document = buf.Read<IDocument>();
        }

        return new TMessageMediaGame
        {
            Game = new TGame
            {
                Id = id,
                AccessHash = accessHash,
                ShortName = shortNameStr,
                Title = title,
                Description = description,
                Photo = photo,
                Document = document
            }
        };
    }

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0
        };
    }

    private static IMessageMedia CreateMediaPaidMedia(TInputMediaPaidMedia inputMediaPaidMedia)
    {
        // Paid media requires server-side persistence (PaidMediaDocument) and preview generation in
        // IPaidMediaService; allowing a fallback through MediaHelper would produce broken messages
        // with empty previews and no backing record.
        RpcErrors.RpcErrors400.ExtendedMediaInvalid.ThrowRpcError();
        return null!;
    }

    /// <summary>
    /// Builds the media for a freshly sent checklist, which by definition has no completions yet.
    /// Editing an existing checklist must NOT go through here — it has to carry the previous
    /// completions over (see EditMessageHandler), otherwise every edit would clear all the ticks.
    /// </summary>
    private IMessageMedia CreateMediaTodo(TInputMediaTodo inputMediaTodo)
    {
        return TodoMediaFactory.Create(inputMediaTodo.Todo, []);
    }

    /// <summary>
    /// Builds the client facing half of an invoice.
    /// </summary>
    /// <remarks>
    /// Everything the payment flow runs on — payload, provider token, and the <c>invoice</c> flags
    /// beyond <c>shipping_address_requested</c> — has no place in <c>messageMediaInvoice</c> and is
    /// kept server side by <see cref="BotInvoiceHelper"/> instead, which <c>SendMediaHandler</c> writes
    /// alongside the message.
    /// </remarks>
    private IMessageMedia CreateMediaInvoice(TInputMediaInvoice inputMediaInvoice)
    {
        var invoice = inputMediaInvoice.Invoice;

        return new TMessageMediaInvoice
        {
            Title = inputMediaInvoice.Title,
            Description = inputMediaInvoice.Description,
            // inputWebDocument does not implement IWebDocument, so the old `as IWebDocument` cast
            // silently dropped every bot supplied invoice photo.
            Photo = BotInvoiceHelper.ToWebDocument(inputMediaInvoice.Photo),
            Currency = invoice?.Currency ?? BotInvoiceHelper.StarsCurrency,
            TotalAmount = BotInvoiceHelper.GetTotalAmount(invoice),
            StartParam = inputMediaInvoice.StartParam ?? string.Empty,
            ShippingAddressRequested = invoice?.ShippingAddressRequested ?? false,
            Test = invoice?.Test ?? false
        };
    }
}
