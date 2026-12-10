using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stories;

/// <summary>
/// Starts a live <a href="https://corefork.telegram.org/api/stories">Telegram Story</a>.
/// Enforces active-story / channel boost quotas, uses the configured datacenter ID, and pushes
/// <c>updateStory</c> to eligible viewers.
/// <para><c>See <a href="https://corefork.telegram.org/method/stories.startLive"/> </c></para>
/// </summary>
internal sealed class StartLiveHandler(
    IIdGenerator idGenerator,
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IStoryAccessService storyAccessService,
    IStoryConfigProvider storyConfigProvider,
    IUserAppService userAppService,
    IMessageEntityService messageEntityService,
    IFileReferenceHelper fileReferenceHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IStoryUpdatesSender? storyUpdatesSender = null,
    IBoostLevelCalculator? boostLevelCalculator = null,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<RequestStartLive, IUpdates>
{
    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");
    private readonly IMongoCollection<GroupCallRtmpStreamDocument> _rtmpStreamCollection =
        mongoDatabase.GetCollection<GroupCallRtmpStreamDocument>("group_call_rtmp_streams");

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestStartLive obj)
    {
        // Starting a live story posts a story as the peer, so it needs the same right as sendStory.
        var (ownerPeerId, ownerPeerType) =
            await storyAccessService.ResolveOwnedPeerAsync(obj.Peer, input.UserId, StoryRight.Post);

        var ownerPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (ownerPeer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            return null!;
        }

        var currentDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var period = storyConfigProvider.GetExpirePeriod();
        long expireDate = currentDate + period;

        var existingStory = await _storyCollection.Find(s =>
                s.OwnerPeerId == ownerPeerId &&
                s.OwnerPeerType == ownerPeerType &&
                s.RandomId == obj.RandomId &&
                s.IsLive &&
                !s.Deleted)
            .FirstOrDefaultAsync();
        if (existingStory != null)
        {
            var existingCall = await _groupCallCollection
                .Find(call => call.CallId == existingStory.GroupCallId)
                .FirstOrDefaultAsync();
            if (existingCall != null)
            {
                return BuildUpdates(existingCall, existingStory, obj.RandomId);
            }
        }

        var isPremium = (await userAppService.GetAsync((long?)input.UserId))?.Premium ?? false;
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

        if (obj.SendPaidMessagesStars.HasValue)
        {
            var maxPaidStars = appConfigHelper?.GetInt64Value("stars_groupcall_message_amount_max", 35000) ?? 35000;
            if (obj.SendPaidMessagesStars.Value < 0 || obj.SendPaidMessagesStars.Value > maxPaidStars)
            {
                RpcErrors.RpcErrors400.StarsAmountInvalid.ThrowRpcError();
            }
        }

        if (!string.IsNullOrEmpty(obj.Caption) && obj.Caption.Length > storyConfigProvider.GetCaptionLengthLimit(isPremium))
        {
            RpcErrors.RpcErrors400.MediaCaptionTooLong.ThrowRpcError();
        }

        await EnsureActiveStoryLimitAsync(ownerPeerId, ownerPeerType, isPremium, currentDate);

        // Story ids belong to the owner peer, not to the admin who started the stream.
        var storyId = await idGenerator.NextIdAsync(IdType.StoryId, ownerPeerId);
        var groupCallId = await idGenerator.NextIdAsync(IdType.MessageId, input.UserId);
        var groupCallAccessHash = GroupCallStateHelper.CreateAccessHash();
        var streamId = GroupCallRtmpHelper.GetStreamId(ownerPeerId, (int)ownerPeer.PeerType, liveStory: true);
        var savedRtmpStream = obj.RtmpStream
            ? await _rtmpStreamCollection.Find(stream => stream.Id == streamId).FirstOrDefaultAsync()
            : null;
        if (obj.RtmpStream && savedRtmpStream == null)
        {
            savedRtmpStream = GroupCallRtmpHelper.CreateStreamDocument(
                streamId,
                ownerPeerId,
                (int)ownerPeer.PeerType,
                GroupCallRtmpHelper.GetRtmpStreamUrl(options.CurrentValue),
                date: (int)currentDate);
            await _rtmpStreamCollection.ReplaceOneAsync(
                stream => stream.Id == streamId,
                savedRtmpStream,
                new ReplaceOptions { IsUpsert = true });
        }

        var rtmpUrl = obj.RtmpStream
            ? GroupCallRtmpHelper.GetStoredOrDefault(
                savedRtmpStream?.Url,
                GroupCallRtmpHelper.GetRtmpStreamUrl(options.CurrentValue))
            : null;
        var streamKey = obj.RtmpStream
            ? savedRtmpStream?.Key
            : null;

        var privacyRules = StoryHelper.ParsePrivacyRules(obj.PrivacyRules);
        var isCloseFriends = privacyRules.Any(r => r.Type == StoryPrivacyRuleType.AllowCloseFriends);
        var messagesEnabled = obj.MessagesEnabled ?? true;

        var captionEntities = (await messageEntityService.ProcessAsync(
                obj.Caption,
                obj.Entities,
                options: new MessageEntityProcessingOptions
                {
                    AllowManualEntities = storyConfigProvider.AreEntitiesAllowed(isPremium),
                    ResolveMentionedUsers = false
                }))
            .Entities;

        var dcId = options.CurrentValue.ThisDcId > 0 ? options.CurrentValue.ThisDcId : 1;

        var storyDocument = new StoryDocument
        {
            Id = ObjectId.GenerateNewId(),
            OwnerPeerId = ownerPeerId,
            OwnerPeerType = ownerPeerType,
            StoryId = storyId,
            Date = currentDate,
            ExpireDate = expireDate,
            Caption = obj.Caption,
            Entities = StoryHelper.SerializeEntities(captionEntities),
            Pinned = obj.Pinned,
            Archived = false,
            ExpiredNotified = false,
            NoForwards = obj.Noforwards,
            MediaDcId = dcId,
            ViewsCount = 0,
            ForwardsCount = 0,
            ReactionsCount = 0,
            Period = period,
            IsLive = true,
            PrivacyRules = privacyRules,
            CloseFriends = isCloseFriends,
            RtmpStream = obj.RtmpStream,
            MessagesEnabled = messagesEnabled,
            SendPaidMessagesStars = obj.SendPaidMessagesStars ?? 0,
            GroupCallId = groupCallId,
            GroupCallAccessHash = groupCallAccessHash,
            RtmpUrl = rtmpUrl,
            RtmpStreamKey = streamKey,
            RandomId = obj.RandomId
        };

        var groupCallDoc = new GroupCallDocument
        {
            Id = groupCallId,
            CallId = groupCallId,
            AccessHash = groupCallAccessHash,
            RandomId = unchecked((int)obj.RandomId),
            PeerId = ownerPeerId,
            PeerType = (int)ownerPeer.PeerType,
            CreatorId = input.UserId,
            RtmpStream = obj.RtmpStream,
            RtmpUrl = rtmpUrl,
            RtmpStreamKey = streamKey,
            LiveStory = true,
            StoryId = storyId,
            MessagesEnabled = messagesEnabled,
            SendPaidMessagesStars = obj.SendPaidMessagesStars,
            Version = 1,
            Date = (int)currentDate
        };

        await _groupCallCollection.InsertOneAsync(groupCallDoc);
        await _storyCollection.InsertOneAsync(storyDocument);

        if (storyUpdatesSender != null)
        {
            await storyUpdatesSender.PushStoryUpdateAsync(
                storyDocument,
                new TUpdates
                {
                    Updates = new TVector<IUpdate>
                    {
                        new TUpdateStory
                        {
                            Peer = StoryHelper.CreatePeer(ownerPeerType, ownerPeerId),
                            Story = StoryHelper.ConvertToStoryItem(fileReferenceHelper, storyDocument)
                        }
                    },
                    Chats = new TVector<IChat>(),
                    Users = new TVector<IUser>(),
                    Date = CurrentDate
                },
                excludeUserId: input.UserId);
        }

        return BuildUpdates(groupCallDoc, storyDocument, obj.RandomId);
    }

    private async Task EnsureActiveStoryLimitAsync(long ownerPeerId, int ownerPeerType, bool isPremium, long currentTime)
    {
        if (ownerPeerType == StoryHelper.PeerTypeChannel)
        {
            if (boostLevelCalculator != null)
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

    private IUpdates BuildUpdates(GroupCallDocument groupCall, StoryDocument storyDocument, long randomId)
    {
        var storyItem = StoryHelper.ConvertToStoryItem(fileReferenceHelper, storyDocument, groupCall.CreatorId);

        return GroupCallStateHelper.Updates(
            new TUpdateStoryID { Id = storyDocument.StoryId, RandomId = randomId },
            new TUpdateStory
            {
                Peer = StoryHelper.CreatePeer(storyDocument.OwnerPeerType, storyDocument.OwnerPeerId),
                Story = storyItem
            });
    }
}
