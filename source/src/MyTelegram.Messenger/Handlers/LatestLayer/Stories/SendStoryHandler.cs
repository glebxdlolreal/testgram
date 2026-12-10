using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Services.Stats.Ingestion;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stories;

/// <summary>
/// Uploads a <a href="https://corefork.telegram.org/api/stories">Telegram Story</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/stories.sendStory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SendStoryHandler(
    IIdGenerator idGenerator,
    IMongoDatabase mongoDatabase,
    IMetricsStore metricsStore,
    IUserAppService userAppService,
    ITokenizer tokenizer,
    IStoryAccessService storyAccessService,
    IStoryAlbumService storyAlbumService,
    IStoryConfigProvider storyConfigProvider,
    IStoryMediaService storyMediaService,
    IStoryUpdatesSender storyUpdatesSender,
    IMessageEntityService messageEntityService,
    IFileReferenceHelper fileReferenceHelper,
    IBoostLevelCalculator boostLevelCalculator,
    IPublicForwardStore? publicForwardStore = null,
    IChannelAppService? channelAppService = null,
    IStoryResponseBuilder? storyResponseBuilder = null)
    : RpcResultObjectHandler<RequestSendStory, IUpdates>
{
    /// <summary>
    /// The periods official clients offer, in seconds (6h, 12h, 24h, 48h). Anything else is rejected with
    /// STORY_PERIOD_INVALID; non-Premium users are limited to 24h.
    /// </summary>
    private static readonly int[] AllowedPeriods = [6 * 3600, 12 * 3600, 86400, 2 * 86400];

    private const int DefaultPeriod = 86400;

    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestSendStory obj)
    {
        var (ownerPeerId, ownerPeerType) =
            await storyAccessService.ResolveOwnedPeerAsync(obj.Peer, input.UserId, StoryRight.Post);

        if (obj.Media == null)
        {
            RpcErrors.RpcErrors400.MediaEmpty.ThrowRpcError();
        }

        var userReadModel = await userAppService.GetAsync((long?)input.UserId);
        var isPremium = userReadModel?.Premium ?? false;

        if (!storyConfigProvider.IsPostingAllowed(isPremium))
        {
            var mode = storyConfigProvider.GetString("stories_posting", "enabled");
            if (string.Equals(mode, "premium", StringComparison.OrdinalIgnoreCase))
            {
                RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
            }
            else
            {
                new RpcError(400, "STORIES_DISABLED").ThrowRpcError();
            }
        }

        var period = ValidatePeriod(obj.Period, isPremium);
        ValidateCaption(obj.Caption, isPremium);

        await EnsureActiveStoryLimitAsync(ownerPeerId, ownerPeerType, isPremium);

        var currentDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expireDate = currentDate + period;

        // Deduplicate retries of the same send: random_id identifies the client's attempt.
        if (obj.RandomId != 0)
        {
            var existing = await _storyCollection
                .Find(s => s.RandomId == obj.RandomId &&
                           s.OwnerPeerId == ownerPeerId &&
                           s.OwnerPeerType == ownerPeerType)
                .FirstOrDefaultAsync();

            if (existing != null)
            {
                var (existingPhoto, existingDocument) = await LoadStoryMediaReadModelsAsync(existing);
                return BuildUpdates(existing, obj.RandomId, input.UserId, existingPhoto, existingDocument);
            }
        }

        var storyDocument = new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = ownerPeerId,
            OwnerPeerType = ownerPeerType,
            Date = currentDate,
            ExpireDate = expireDate,
            Caption = obj.Caption,
            Pinned = obj.Pinned,
            // Non-pinned stories start active and are marked Archived + ExpiredNotified when they expire.
            Archived = false,
            ExpiredNotified = false,
            NoForwards = obj.Noforwards,
            RandomId = obj.RandomId,
            Period = period,
            AlbumIds = obj.Albums?.Distinct().ToList() ?? [],
            ViewsCount = 0,
            ForwardsCount = 0,
            ReactionsCount = 0
        };

        var sourceStory = await ValidateAndApplyForwardSourceAsync(storyDocument, obj, input.UserId);

        // Story ids are per owner peer, so a channel's stories are numbered by the channel and not by
        // whichever admin happened to post them.
        var storyId = await idGenerator.NextIdAsync(IdType.StoryId, ownerPeerId);

        var media = await storyMediaService.SaveStoryMediaAsync(obj.Media, input.UserId);
        var hashtags = StoryHelper.ExtractHashtags(obj.Caption);
        var privacyRules = StoryHelper.ParsePrivacyRules(obj.PrivacyRules);

        // stories_entities decides whether this account may style its captions at all. Autogenerated
        // entities (links, hashtags, mentions) are produced either way — they are the server's, not
        // the user's. See https://corefork.telegram.org/api/config#stories-entities
        var captionEntities = (await messageEntityService.ProcessAsync(
                obj.Caption,
                obj.Entities,
                options: new MessageEntityProcessingOptions
                {
                    AllowManualEntities = storyConfigProvider.AreEntitiesAllowed(isPremium),
                    ResolveMentionedUsers = false
                }))
            .Entities;

        storyDocument.StoryId = storyId;
        storyDocument.MediaType = media.MediaType;
        storyDocument.MediaFileId = media.FileId;
        storyDocument.MediaAccessHash = media.AccessHash;
        storyDocument.MediaFileReference = media.FileReference;
        storyDocument.MediaDcId = media.DcId;
        storyDocument.MediaSize = media.Size;
        storyDocument.MediaMimeType = media.MimeType;
        storyDocument.VideoWidth = media.VideoWidth;
        storyDocument.VideoHeight = media.VideoHeight;
        storyDocument.VideoDuration = media.VideoDuration;
        storyDocument.StrippedThumbBytes = media.StrippedThumbBytes;
        storyDocument.PrivacyRules = privacyRules;
        storyDocument.CloseFriends = privacyRules.Any(r => r.Type == StoryPrivacyRuleType.AllowCloseFriends);
        storyDocument.MediaAreas = StoryMediaAreaHelper.Parse(obj.MediaAreas);
        storyDocument.Entities = StoryHelper.SerializeEntities(captionEntities);
        storyDocument.Hashtags = hashtags;
        storyDocument.HashtagTokens = BuildHashtagTokens(hashtags);

        ApplyMusic(storyDocument, obj.Music);

        await _storyCollection.InsertOneAsync(storyDocument);

        if (sourceStory != null)
        {
            await _storyCollection.UpdateOneAsync(
                s => s.Id == sourceStory.Id,
                Builders<StoryDocument>.Update.Inc(s => s.ForwardsCount, 1));

            await RecordStoryShareStatsAsync(sourceStory, storyDocument);
        }

        foreach (var albumId in storyDocument.AlbumIds)
        {
            await storyAlbumService.RefreshIconAsync(ownerPeerId, ownerPeerType, albumId);
        }

        await RecordStatsAsync(storyDocument, ownerPeerId, ownerPeerType, storyId);

        var (photo, document) = await LoadStoryMediaReadModelsAsync(storyDocument);

        var updates = BuildUpdates(storyDocument, obj.RandomId, input.UserId, photo, document);

        // The poster gets the story in this RPC's result; everyone else needs a push.
        await storyUpdatesSender.PushStoryUpdateAsync(
            storyDocument,
            new TUpdates
            {
                Updates = new TVector<IUpdate>
                {
                    new TUpdateStory
                    {
                        Peer = StoryHelper.CreatePeer(ownerPeerType, ownerPeerId),
                        Story = StoryHelper.ConvertToStoryItem(fileReferenceHelper, storyDocument,
                            photo: photo, document: document)
                    }
                },
                Chats = new TVector<IChat>(),
                Users = new TVector<IUser>(),
                Date = CurrentDate
            },
            excludeUserId: input.UserId);

        return updates;
    }

    private int ValidatePeriod(int? requestedPeriod, bool isPremium)
    {
        var defaultPeriod = storyConfigProvider.GetExpirePeriod();
        if (!requestedPeriod.HasValue)
        {
            return defaultPeriod;
        }

        var period = requestedPeriod.Value;

        if (!AllowedPeriods.Contains(period) && period != defaultPeriod)
        {
            RpcErrors.RpcErrors400.StoryPeriodInvalid.ThrowRpcError();
        }

        if (!isPremium && period != defaultPeriod)
        {
            RpcErrors.RpcErrors400.PremiumAccountRequired.ThrowRpcError();
        }

        return period;
    }

    private void ValidateCaption(string? caption, bool isPremium)
    {
        if (string.IsNullOrEmpty(caption))
        {
            return;
        }

        if (caption.Length > storyConfigProvider.GetCaptionLengthLimit(isPremium))
        {
            RpcErrors.RpcErrors400.MediaCaptionTooLong.ThrowRpcError();
        }
    }

    /// <summary>
    /// Enforces <c>story_expiring_limit_*</c> for user peers and the boost-level daily quota
    /// (<c>1 story / 24h</c> per boost level, minimum level 1) for channels and supergroups.
    /// See https://corefork.telegram.org/api/boost#posting-stories-as-a-channel
    /// </summary>
    private async Task EnsureActiveStoryLimitAsync(long ownerPeerId, int ownerPeerType, bool isPremium)
    {
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (ownerPeerType == StoryHelper.PeerTypeChannel)
        {
            var level = await boostLevelCalculator.GetLevelAsync(ownerPeerId);
            if (level <= 0)
            {
                RpcErrors.RpcErrors400.BoostsRequired.ThrowRpcError();
            }

            var sentLast24h = await _storyCollection.CountDocumentsAsync(
                Builders<StoryDocument>.Filter.And(
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, ownerPeerId),
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, StoryHelper.PeerTypeChannel),
                    Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
                    Builders<StoryDocument>.Filter.Gte(s => s.Date, currentTime - 86400)));

            if (sentLast24h >= level)
            {
                RpcErrors.RpcErrors400.StoriesTooMuch.ThrowRpcError();
            }

            return;
        }

        if (ownerPeerType != StoryHelper.PeerTypeUser)
        {
            return;
        }

        var activeCount = await _storyCollection.CountDocumentsAsync(
            Builders<StoryDocument>.Filter.And(
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, ownerPeerId),
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, ownerPeerType),
                Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
                Builders<StoryDocument>.Filter.Gte(s => s.ExpireDate, currentTime)));

        if (activeCount >= storyConfigProvider.GetExpiringLimit(isPremium))
        {
            RpcErrors.RpcErrors400.StoriesTooMuch.ThrowRpcError();
        }
    }

    private List<long> BuildHashtagTokens(List<string> hashtags)
    {
        if (hashtags.Count == 0)
        {
            return [];
        }

        // Tokens are only produced when search-index encryption is configured; the plain Hashtags list
        // is what the search actually matches on, so a null here is fine.
        var tokens = tokenizer.BuildSearchTokens(string.Join(' ', hashtags));
        return tokens ?? [];
    }

    private static void ApplyMusic(StoryDocument storyDocument, IInputDocument? music)
    {
        if (music is TInputDocument inputDocument)
        {
            storyDocument.MusicDocumentId = inputDocument.Id;
            storyDocument.MusicAccessHash = inputDocument.AccessHash;
        }
    }

    private async Task<StoryDocument?> ValidateAndApplyForwardSourceAsync(
        StoryDocument storyDocument,
        RequestSendStory obj,
        long selfUserId)
    {
        if (obj.FwdFromId == null || !obj.FwdFromStory.HasValue)
        {
            return null;
        }

        var (fwdPeerId, fwdPeerType) = await storyAccessService.ResolveReadablePeerAsync(obj.FwdFromId, selfUserId);

        var sourceStory = await _storyCollection
            .Find(s => s.OwnerPeerId == fwdPeerId &&
                       s.OwnerPeerType == fwdPeerType &&
                       s.StoryId == obj.FwdFromStory.Value &&
                       !s.Deleted)
            .FirstOrDefaultAsync();

        if (sourceStory == null)
        {
            RpcErrors.RpcErrors400.StoryIdInvalid.ThrowRpcError();
        }

        var viewerContext = await storyAccessService.GetViewerContextAsync(
            selfUserId,
            fwdPeerType == StoryHelper.PeerTypeUser ? [fwdPeerId] : null);

        if (!StoryHelper.CanViewStory(sourceStory!, selfUserId, viewerContext))
        {
            RpcErrors.RpcErrors400.StoryIdInvalid.ThrowRpcError();
        }

        if (sourceStory!.NoForwards)
        {
            RpcErrors.RpcErrors400.ChatForwardsRestricted.ThrowRpcError();
        }

        if (sourceStory.IsLive)
        {
            RpcErrors.RpcErrors400.StoryIdInvalid.ThrowRpcError();
        }

        storyDocument.FwdFromPeerId = fwdPeerId;
        storyDocument.FwdFromPeerType = fwdPeerType;
        storyDocument.FwdFromStoryId = obj.FwdFromStory.Value;
        storyDocument.FwdModified = obj.FwdModified;

        return sourceStory;
    }

    private async Task RecordStatsAsync(StoryDocument storyDocument, long ownerPeerId, int ownerPeerType, int storyId)
    {
        // Stats ingestion: the story's post date (gauge) enables newest-first ordering in
        // recent-post interactions and marks the story entity as existing for stats.getStoryStats;
        // the channel-level story count is the denominator of the per-story means.
        var storyPostTime = (int)storyDocument.Date;
        var storyUtcDay = StatsIngestionTime.ToUtcDayOrNow(storyPostTime);

        await metricsStore.RecordAsync(
            new StatsEntityKey(StatsEntityType.Story, ownerPeerId, storyId), StatsMetricNames.PostDate,
            storyUtcDay, storyPostTime > 0 ? storyPostTime : StatsIngestionTime.CurrentUnixTime());

        if (ownerPeerType == StoryHelper.PeerTypeChannel)
        {
            await metricsStore.RecordAsync(
                new StatsEntityKey(StatsEntityType.Channel, ownerPeerId, 0), StatsMetricNames.StoryPosts,
                storyUtcDay, 1);
        }
    }

    private async Task RecordStoryShareStatsAsync(StoryDocument sourceStory, StoryDocument repostStory)
    {
        var utcDay = StatsIngestionTime.ToUtcDayOrNow((int)repostStory.Date);

        // Per-story share counter on the source story entity.
        await metricsStore.RecordAsync(
            new StatsEntityKey(StatsEntityType.Story, sourceStory.OwnerPeerId, sourceStory.StoryId),
            StatsMetricNames.Shares,
            utcDay,
            1);

        // Channel-level story shares metric for broadcast/channel story interactions and shares-per-story mean.
        if (sourceStory.OwnerPeerType == StoryHelper.PeerTypeChannel)
        {
            await metricsStore.RecordAsync(
                new StatsEntityKey(StatsEntityType.Channel, sourceStory.OwnerPeerId, 0),
                StatsMetricNames.StoryShares,
                utcDay,
                1);
        }

        // Record public repost in IPublicForwardStore (ForwardSourceType.Story) so stats.getStoryPublicForwards
        // and story views/reactions lists surface the public repost.
        if (publicForwardStore == null)
        {
            return;
        }

        var isPublicRepost = false;
        PeerType forwardingPeerType;
        if (repostStory.OwnerPeerType == StoryHelper.PeerTypeChannel)
        {
            forwardingPeerType = PeerType.Channel;
            var channel = channelAppService != null
                ? await channelAppService.GetAsync((long?)repostStory.OwnerPeerId)
                : null;
            isPublicRepost = channel != null && !channel.IsDeleted && !string.IsNullOrEmpty(channel.UserName);
        }
        else
        {
            forwardingPeerType = PeerType.User;
            isPublicRepost = repostStory.PrivacyRules.Count == 0 ||
                             repostStory.PrivacyRules.Any(r => r.Type == StoryPrivacyRuleType.AllowAll);
        }

        if (!isPublicRepost)
        {
            return;
        }

        var sourceKey = new ForwardSourceKey(ForwardSourceType.Story, sourceStory.OwnerPeerId, sourceStory.StoryId);
        var orderKey = PublicForwardIngestionSubscriber.ComputeOrderKey((int)repostStory.Date, repostStory.StoryId);
        await publicForwardStore.RecordAsync(
            sourceKey,
            new PublicForwardRecord(
                repostStory.OwnerPeerId,
                repostStory.StoryId,
                orderKey,
                ForwardTargetType.Story,
                forwardingPeerType));
    }

    private async Task<(IPhotoReadModel? Photo, IDocumentReadModel? Document)> LoadStoryMediaReadModelsAsync(
        StoryDocument storyDocument)
    {
        if (storyResponseBuilder == null)
        {
            return (null, null);
        }

        if (storyDocument.MediaType == 1)
        {
            var photos = await storyResponseBuilder.GetStoryPhotosAsync([storyDocument]);
            photos.TryGetValue(storyDocument.MediaFileId, out var photo);
            return (photo, null);
        }

        if (storyDocument.MediaType == 2)
        {
            var documents = await storyResponseBuilder.GetStoryDocumentsAsync([storyDocument]);
            documents.TryGetValue(storyDocument.MediaFileId, out var document);
            return (null, document);
        }

        return (null, null);
    }

    private IUpdates BuildUpdates(
        StoryDocument storyDocument,
        long randomId,
        long requestingUserId,
        IPhotoReadModel? photo,
        IDocumentReadModel? document)
    {
        return new TUpdates
        {
            Updates = new TVector<IUpdate>
            {
                new TUpdateStoryID
                {
                    Id = storyDocument.StoryId,
                    RandomId = randomId
                },
                new TUpdateStory
                {
                    Peer = StoryHelper.CreatePeer(storyDocument.OwnerPeerType, storyDocument.OwnerPeerId),
                    Story = StoryHelper.ConvertToStoryItem(fileReferenceHelper,
                        storyDocument, requestingUserId, includePrivacy: true, photo: photo, document: document)
                }
            },
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = CurrentDate
        };
    }
}
