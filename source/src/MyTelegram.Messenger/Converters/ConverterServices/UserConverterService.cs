using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;
using TPeerSettings = MyTelegram.Schema.TPeerSettings;

using MyTelegram.Converters.Mappers;

namespace MyTelegram.Messenger.Converters.ConverterServices;

public class UserConverterService(
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IPhotoAppService photoAppService,
    IPrivacyAppService privacyAppService,
    IPrivacyHelper privacyHelper,
    IContactHelper contactHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserStatusCacheAppService userStatusCacheAppService,
    ILayeredService<IUserConverter> userLayeredService,
    ILayeredService<IUserFullConverter> userFullLayeredService,
    ILayeredService<IEmojiStatusConverter> emojiStatusLayeredService,
    IEmojiStatusResolver emojiStatusResolver,
    ILayeredService<IPhotoConverter> photoLayeredService,
    IBotVerificationCache botVerificationCache,
    IBlockCacheAppService blockCacheAppService,
    IMongoDatabase mongoDatabase,
    IOptions<MyTelegramMessengerServerOptions>? options = null) : IUserConverterService, ITransientDependency
{
    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");

    public async Task<TUser> GetUserAsync(IRequestWithAccessHashKeyId request, long userId, bool skipSetContactProperties = true,
        bool skipCheckPrivacy = false)
    {
        var userReadModel = await userAppService.GetAsync(userId);
        if (userReadModel == null)
        {
            throw new RpcException(RpcErrors.RpcErrors400.UserIdInvalid);
        }

        await botVerificationCache.EnsureFreshAsync();

        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null;
        IContactReadModel? myContactReadModel = null;
        IContactReadModel? targetUserContactReadModel = null;
        // Contacts are also required when evaluating privacy: without them the viewer looks
        // like a stranger and allowContacts rules would hide data from actual contacts.
        if (!skipSetContactProperties || !skipCheckPrivacy)
        {
            var contactReadModels =
                await queryProcessor.ProcessAsync(new GetContactListBySelfIdAndTargetUserIdQuery(request.UserId, userId));
            myContactReadModel =
                contactReadModels?.FirstOrDefault(p => p.SelfUserId == request.UserId && p.TargetUserId == userId);
            targetUserContactReadModel =
                contactReadModels?.FirstOrDefault(p => p.SelfUserId == userId && p.TargetUserId == request.UserId);
        }
        var photoReadModels = (await photoAppService.GetPhotosAsync(userReadModel, myContactReadModel)).ToDictionary(k => k.PhotoId);

        if (!skipCheckPrivacy)
        {
            privacyReadModels = await privacyAppService.GetPrivacyListAsync(userId);
        }

        var (closeFriendIds, storiesHiddenUserIds) = await LoadViewerUserFlagsAsync(request.UserId);
        var blockedByOwnerIds = request.UserId > 0 && request.UserId != userId
            ? await blockCacheAppService.GetBlockedByUserIdsAsync(request.UserId, [userId]) ?? []
            : [];
        var user = ToUserCore(request, userReadModel, photoReadModels, myContactReadModel, targetUserContactReadModel,
            privacyReadModels, closeFriendIds, storiesHiddenUserIds, blockedByOwnerIds);

        if (!skipCheckPrivacy && request.UserId > 0 && request.UserId != userId && !userReadModel.Bot &&
            userReadModel.IsDeleted != true &&
            user.Status is TUserStatusOnline or TUserStatusOffline)
        {
            await ApplyStatusReciprocityAsync(request.UserId, [user],
                myContactReadModel == null && targetUserContactReadModel == null
                    ? []
                    : new IContactReadModel?[] { myContactReadModel, targetUserContactReadModel }.Where(p => p != null).Cast<IContactReadModel>().ToList());
        }

        await BotForumSettings.ApplyAsync(mongoDatabase, [user]);
        return user;
    }

    public async Task<List<TUser>> GetUserListAsync(IRequestWithAccessHashKeyId request, List<long> userIds,
        bool skipSetContactProperties = true,
        bool skipCheckPrivacy = false)
    {
        var userReadModels = await userAppService.GetListAsync(userIds);
        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null;
        IReadOnlyCollection<IContactReadModel>? contactReadModels = null;
        if (!skipSetContactProperties || !skipCheckPrivacy)
        {
            contactReadModels = await queryProcessor.ProcessAsync(new GetContactListQuery(request.UserId, userIds));
        }

        var photoReadModels = await photoAppService.GetPhotosAsync(userReadModels, contactReadModels);

        if (!skipCheckPrivacy)
        {
            privacyReadModels = await privacyAppService.GetPrivacyListAsync(userIds);
        }

        var users = await ToUserListAsync(request, userReadModels, photoReadModels, contactReadModels, privacyReadModels);
        if (!skipCheckPrivacy && request.UserId > 0)
        {
            await ApplyStatusReciprocityAsync(request.UserId, users, contactReadModels);
        }

        return users;
    }

    public async Task ApplyStatusReciprocityAsync(long selfUserId, IReadOnlyCollection<TUser> users,
        IReadOnlyCollection<IContactReadModel>? contactReadModels)
    {
        var candidates = users
            .Where(u => u.Id != selfUserId &&
                        !u.Bot &&
                        !u.Deleted &&
                        u.Status is TUserStatusOnline or TUserStatusOffline)
            .ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var selfUser = await userAppService.GetAsync((long?)selfUserId);
        if (selfUser == null || selfUser.Premium)
        {
            return;
        }

        var selfPrivacyList = await privacyAppService.GetPrivacyListAsync(selfUserId);
        var selfStatusPrivacy = selfPrivacyList.FirstOrDefault(p => p.PrivacyType == PrivacyType.StatusTimestamp);
        if (selfStatusPrivacy == null)
        {
            return;
        }

        var myContacts = contactReadModels?
            .Where(p => p.SelfUserId == selfUserId)
            .DistinctBy(p => p.TargetUserId)
            .ToDictionary(k => k.TargetUserId) ?? [];
        var targetUserContacts = contactReadModels?
            .Where(p => p.TargetUserId == selfUserId)
            .DistinctBy(p => p.SelfUserId)
            .ToDictionary(k => k.SelfUserId) ?? [];

        foreach (var candidate in candidates)
        {
            myContacts.TryGetValue(candidate.Id, out var selfHasTarget);
            targetUserContacts.TryGetValue(candidate.Id, out var targetHasSelf);
            // From self's perspective evaluating whether candidate can see self's status:
            // candidate is a contact of self iff selfHasTarget != null.
            var reverseContactType = contactHelper.GetContactType(targetHasSelf, selfHasTarget);
            privacyHelper.ApplyPrivacy(selfStatusPrivacy,
                _ => PrivacyMaskingHelper.HideStatusTimestamp(candidate, byMe: true),
                candidate.Id,
                reverseContactType);
        }
    }

    public IUserFull ToUserFull(IRequestWithAccessHashKeyId request,
        IUserReadModel userReadModel,
        IReadOnlyCollection<IPhotoReadModel>? photoReadModels,
        IReadOnlyCollection<IContactReadModel>? contactReadModels,
        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels)
    {
        var userId = userReadModel.UserId;
        var isOfficialUserId = userId == MyTelegramConsts.NotificationServiceUserId;
        var phoneCallAvailable = !isOfficialUserId &&
                                 !userReadModel.Bot &&
                                 userId != request.UserId;
        var userFull = userFullLayeredService.GetConverter(Layers.LayerLatest).ToUserFull(userReadModel);
        userFull.CanPinMessage = !isOfficialUserId;

        if (userReadModel.IsDeleted == true)
        {
            userFull.Settings = new TPeerSettings();
            userFull.NotifySettings = new TPeerNotifySettings();

            return userFull;
        }

        userFull.PhoneCallsAvailable = phoneCallAvailable;
        userFull.VideoCallsAvailable = phoneCallAvailable;
        userFull.PhoneCallsPrivate = isOfficialUserId;

        var photos = photoReadModels?.ToDictionary(k => k.PhotoId) ?? [];

        if (userReadModel.ProfilePhotoId != null)
        {
            if (photos.TryGetValue(userReadModel.ProfilePhotoId.Value, out var profilePhotoReadModel))
            {
                userFull.ProfilePhoto = photoLayeredService.GetConverter(Layers.LayerLatest).ToPhoto(profilePhotoReadModel);
            }
        }

        if (userReadModel.FallbackPhotoId != null)
        {
            if (photos.TryGetValue(userReadModel.FallbackPhotoId.Value, out var fallbackPhotoReadModel))
            {
                userFull.FallbackPhoto = photoLayeredService.GetConverter(Layers.LayerLatest).ToPhoto(fallbackPhotoReadModel);
            }
        }

        if (request.UserId != userId)
        {
            var myContactReadModel =
                contactReadModels?.FirstOrDefault(p => p.SelfUserId == request.UserId && p.TargetUserId == userId);
            var targetUserContactReadModel =
                contactReadModels?.FirstOrDefault(p => p.SelfUserId == userId && p.TargetUserId == request.UserId);
            var contactType = contactHelper.GetContactType(myContactReadModel, targetUserContactReadModel);

            ApplyPrivacyToUserFull(request.UserId, userFull, privacyReadModels, contactType, out var profilePhotoHidden);
            // Non-self viewers only see fallback_photo when profile_photo is hidden by privacy.
            if (!profilePhotoHidden)
            {
                userFull.FallbackPhoto = null;
            }

            var blockedByTarget = request.UserId > 0 &&
                                  (blockCacheAppService.GetBlockedByUserIds(request.UserId, [userId]) ?? []).Contains(userId);
            if (blockedByTarget)
            {
                userFull.ProfilePhoto = null;
                userFull.FallbackPhoto = null;
                userFull.PhoneCallsAvailable = false;
                userFull.VideoCallsAvailable = false;
                userFull.PhoneCallsPrivate = true;
            }

            if (myContactReadModel is { PhotoId: not null })
            {
                if (photos.TryGetValue(myContactReadModel.PhotoId.Value, out var photoReadModel))
                {
                    userFull.PersonalPhoto = photoLayeredService.GetConverter(Layers.LayerLatest).ToPhoto(photoReadModel);
                }
            }
        }
        else
        {
            userFull.SendPaidMessagesStars = null;
        }

        if (userReadModel.Bot && IsBotOwner(userId, request.UserId))
        {
            // Bot monetization is gated client-side by userFull.can_view_revenue.
            // Balances are stored on the bot user ledger; expose the UI only to
            // the BotFather owner recorded in bot-owners.
            userFull.CanViewRevenue = true;
        }

        return userFull;
    }

    private bool IsBotOwner(long botUserId, long ownerUserId)
    {
        return mongoDatabase.GetCollection<BsonDocument>("bot-owners")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.Eq("OwnerId", ownerUserId))
            .Limit(1)
            .Any();
    }

    public async Task<IUserFull> GetUserFullAsync(IRequestWithAccessHashKeyId request, long userId)
    {
        var userReadModel = await userAppService.GetAsync(userId);
        var privacyReadModels = await privacyAppService.GetPrivacyListAsync(userId);
        IReadOnlyCollection<IContactReadModel>? contactReadModels = null;
        IContactReadModel? myContactReadModel = null;
        if (request.UserId != userId)
        {
            contactReadModels =
              await queryProcessor.ProcessAsync(new GetContactListBySelfIdAndTargetUserIdQuery(request.UserId, userId));
            myContactReadModel =
                contactReadModels?.FirstOrDefault(p => p.SelfUserId == request.UserId && p.TargetUserId == userId);
        }
        var photoReadModels = await photoAppService.GetPhotosAsync(userReadModel, myContactReadModel);

        return ToUserFull(request, userReadModel, photoReadModels, contactReadModels, privacyReadModels);
    }

    public TUser ToUser(IRequestWithAccessHashKeyId request, IUserReadModel userReadModel, IReadOnlyCollection<IPhotoReadModel>? photoReadModels = null,
        IContactReadModel? contactReadModel = null, IContactReadModel? targetUserContactReadModel = null, IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null)
    {
        var photos = photoReadModels?.ToDictionary(k => k.PhotoId);
        var blockedByOwnerIds = request.UserId > 0 && request.UserId != userReadModel.UserId
            ? blockCacheAppService.GetBlockedByUserIds(request.UserId, [userReadModel.UserId]) ?? []
            : [];

        var user = ToUserCore(request, userReadModel, photos, contactReadModel, targetUserContactReadModel,
            privacyReadModels, blockedByOwnerIds: blockedByOwnerIds);
        BotForumSettings.Apply(mongoDatabase, [user]);
        return user;
    }

    public async Task<List<TUser>> ToUserListAsync(IRequestWithAccessHashKeyId request, IReadOnlyCollection<IUserReadModel> userReadModels, IReadOnlyCollection<IPhotoReadModel>? photoReadModels = null,
        IReadOnlyCollection<IContactReadModel>? contactReadModels = null, IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null)
    {
        var userIds = userReadModels.Select(u => u.UserId).ToList();
        var otherUserIds = userIds.Where(id => id > 0 && id != request.UserId).Distinct().ToList();
        var blockedByOwnerIds = request.UserId > 0 && otherUserIds.Count > 0
            ? await blockCacheAppService.GetBlockedByUserIdsAsync(request.UserId, otherUserIds) ?? []
            : [];
        var storiesBlockedByOwnerIds = request.UserId > 0 && otherUserIds.Count > 0
            ? await blockCacheAppService.GetBlockedByUserIdsAsync(request.UserId, otherUserIds, includeMyStoriesFrom: true) ?? []
            : [];
        var storyCandidateUserIds = userIds.Where(id => !storiesBlockedByOwnerIds.Contains(id)).ToList();
        var storyMaxIdsWithLive = await GetStoriesMaxIdsAsync(storyCandidateUserIds);
        var (closeFriendIds, storiesHiddenUserIds) = await LoadViewerUserFlagsAsync(request.UserId);
        await botVerificationCache.EnsureFreshAsync();

        var users = new List<TUser>();

        var photos = photoReadModels?
            .DistinctBy(p => p.PhotoId)
            .ToDictionary(k => k.PhotoId) ?? [];

        var targetUserContacts = contactReadModels?
             .Where(p => p.TargetUserId == request.UserId)
             .DistinctBy(p => p.SelfUserId)
             .ToDictionary(k => k.SelfUserId) ?? [];

        var myContacts = contactReadModels?
             .Where(p => p.SelfUserId == request.UserId)
             .DistinctBy(p => p.TargetUserId)
             .ToDictionary(k => k.TargetUserId) ?? [];

        var groupedPrivacyReadModels = privacyReadModels?.GroupBy(p => p.UserId).ToDictionary(k => k.Key, v => v.ToList()) ?? [];

        foreach (var userReadModel in userReadModels)
        {
            myContacts.TryGetValue(userReadModel.UserId, out var myContactReadModel);
            targetUserContacts.TryGetValue(userReadModel.UserId, out var targetUserContactReadModel);
            groupedPrivacyReadModels.TryGetValue(userReadModel.UserId, out var currentUserPrivacyReadModels);
            var user = ToUserCore(request, userReadModel, photos, myContactReadModel,
                targetUserContactReadModel, currentUserPrivacyReadModels, closeFriendIds, storiesHiddenUserIds,
                blockedByOwnerIds);

            if (!user.Deleted)
            {
                if (!storiesBlockedByOwnerIds.Contains(userReadModel.UserId) &&
                    storyMaxIdsWithLive.TryGetValue(userReadModel.UserId, out var storyInfo))
                {
                    user.StoriesMaxId = new TRecentStory
                    {
                        MaxId = storyInfo.maxId,
                        Live = storyInfo.hasLive
                    };
                }
                else
                {
                    user.StoriesUnavailable = true;
                }
            }

            users.Add(user);
        }

        await BotForumSettings.ApplyAsync(mongoDatabase, users);
        return users;
    }

    public List<TUser> ToUserList(IRequestWithAccessHashKeyId request, IReadOnlyCollection<IUserReadModel> userReadModels, IReadOnlyCollection<IPhotoReadModel>? photoReadModels = null,
        IReadOnlyCollection<IContactReadModel>? contactReadModels = null, IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null)
    {
        var users = new List<TUser>();
        var otherUserIds = userReadModels
            .Select(u => u.UserId)
            .Where(id => id > 0 && id != request.UserId)
            .Distinct()
            .ToList();
        var blockedByOwnerIds = request.UserId > 0 && otherUserIds.Count > 0
            ? blockCacheAppService.GetBlockedByUserIds(request.UserId, otherUserIds) ?? []
            : [];

        var photos = photoReadModels?
            .DistinctBy(p => p.PhotoId)
            .ToDictionary(k => k.PhotoId) ?? [];

        var targetUserContacts = contactReadModels?
             .Where(p => p.TargetUserId == request.UserId)
             .DistinctBy(p => p.SelfUserId)
             .ToDictionary(k => k.SelfUserId) ?? [];

        var myContacts = contactReadModels?
             .Where(p => p.SelfUserId == request.UserId)
             .DistinctBy(p => p.TargetUserId)
             .ToDictionary(k => k.TargetUserId) ?? [];

        var groupedPrivacyReadModels = privacyReadModels?.GroupBy(p => p.UserId).ToDictionary(k => k.Key, v => v.ToList()) ?? [];

        foreach (var userReadModel in userReadModels)
        {
            myContacts.TryGetValue(userReadModel.UserId, out var myContactReadModel);
            targetUserContacts.TryGetValue(userReadModel.UserId, out var targetUserContactReadModel);
            groupedPrivacyReadModels.TryGetValue(userReadModel.UserId, out var currentUserPrivacyReadModels);
            var user = ToUserCore(request, userReadModel, photos, myContactReadModel,
                targetUserContactReadModel, currentUserPrivacyReadModels, blockedByOwnerIds: blockedByOwnerIds);
            users.Add(user);
        }

        BotForumSettings.Apply(mongoDatabase, users);
        return users;
    }

    private async Task<Dictionary<long, (int maxId, bool hasLive)>> GetStoriesMaxIdsAsync(List<long> userIds)
    {
        if (userIds.Count == 0)
            return new Dictionary<long, (int, bool)>();

        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var filter = Builders<StoryDocument>.Filter.And(
            Builders<StoryDocument>.Filter.In(s => s.OwnerPeerId, userIds),
            Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, 0),
            Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
            Builders<StoryDocument>.Filter.Gte(s => s.ExpireDate, currentTime)
        );

        var stories = await _storyCollection.Find(filter).ToListAsync();

        var result = stories
            .GroupBy(s => s.OwnerPeerId)
            .ToDictionary(
                g => g.Key,
                g => {
                    var maxStory = g.OrderByDescending(s => s.StoryId).First();
                    return (maxStory.StoryId, maxStory.IsLive);
                });

        return result;
    }

    private async Task<(HashSet<long> CloseFriends, HashSet<long> StoriesHidden)> LoadViewerUserFlagsAsync(long viewerUserId)
    {
        if (viewerUserId <= 0 || mongoDatabase == null)
        {
            return ([], []);
        }

        var closeFriendIds = new HashSet<long>();
        var storiesHiddenUserIds = new HashSet<long>();

        try
        {
            var closeFriendsCollection = mongoDatabase.GetCollection<CloseFriendDocument>("close_friends");
            if (closeFriendsCollection != null)
            {
                var doc = await closeFriendsCollection
                    .Find(p => p.SelfUserId == viewerUserId)
                    .FirstOrDefaultAsync();
                if (doc?.UserIds != null)
                {
                    foreach (var id in doc.UserIds)
                    {
                        closeFriendIds.Add(id);
                    }
                }
            }
        }
        catch
        {
            // Keep conversion resilient when MongoDB is mocked or unavailable in unit tests.
        }

        try
        {
            var hiddenCollection = mongoDatabase.GetCollection<BsonDocument>("story_hidden_peers");
            if (hiddenCollection != null)
            {
                var filter = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("userId", viewerUserId),
                    Builders<BsonDocument>.Filter.Eq("hidden", true),
                    Builders<BsonDocument>.Filter.Or(
                        Builders<BsonDocument>.Filter.Eq("peerType", StoryHelper.PeerTypeUser),
                        Builders<BsonDocument>.Filter.Exists("peerType", false)));
                var hiddenDocs = await hiddenCollection.Find(filter).ToListAsync();
                foreach (var hiddenDoc in hiddenDocs)
                {
                    if (hiddenDoc.TryGetValue("peerId", out var peerIdVal) && !peerIdVal.IsBsonNull)
                    {
                        storiesHiddenUserIds.Add(peerIdVal.ToInt64());
                    }
                }
            }
        }
        catch
        {
            // Keep conversion resilient when MongoDB is mocked or unavailable in unit tests.
        }

        return (closeFriendIds, storiesHiddenUserIds);
    }

    private TUser ToUserCore(IRequestWithAccessHashKeyId request, IUserReadModel userReadModel,
        Dictionary<long, IPhotoReadModel>? photoReadModels = null,
        IContactReadModel? myContactReadModel = null,
        IContactReadModel? targetUserContactReadModel = null,
        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null,
        HashSet<long>? closeFriendIds = null,
        HashSet<long>? storiesHiddenUserIds = null,
        HashSet<long>? blockedByOwnerIds = null)
    {
        var user = userLayeredService.GetConverter(Layers.LayerLatest).ToUser(userReadModel);
        user.AccessHash = 0;
        if (request.AccessHashKeyId != 0)
        {
            // For bots, use permanent AccessHash from database instead of session-specific
            if (userReadModel.Bot)
            {
                user.AccessHash = userReadModel.AccessHash;
            }
            else
            {
                user.AccessHash = accessHashHelper2.GenerateAccessHash(request.UserId, request.AccessHashKeyId,
                    userReadModel.UserId, AccessHashType.User);
            }
        }

        ApplyBotVerificationIcon(user);

        // Set BotBusiness flag from MongoDB if user is a bot
        if (userReadModel.Bot)
        {
            var userCollection = mongoDatabase.GetCollection<BsonDocument>("eventflow-userreadmodel");
            var botUserDoc = userCollection.Find(Builders<BsonDocument>.Filter.Eq("UserId", userReadModel.UserId)).FirstOrDefault();
            user.BotBusiness = userReadModel.BotBusiness;
            if (user.Id == MyTelegramConsts.BotFatherUserId && Uri.CheckHostName(options?.Value.BotFatherDomain) == UriHostNameType.Dns)
            {
                user.BotHasMainApp = true;
                user.BotInfoVersion = Math.Max(2, user.BotInfoVersion ?? 0);
            }

            // Set BotCanEdit flag if current user owns this bot
            if (botUserDoc != null && botUserDoc.Contains("CreatorUserId") && !botUserDoc["CreatorUserId"].IsBsonNull)
            {
                var creatorUserId = botUserDoc["CreatorUserId"].ToInt64();
                if (creatorUserId == request.UserId)
                {
                    user.BotCanEdit = true;
                }
            }

            if (!user.BotCanEdit && request.UserId > 0 && IsBotOwner(userReadModel.UserId, request.UserId))
            {
                user.BotCanEdit = true;
            }

            if (botUserDoc != null && botUserDoc.TryGetValue("BotCanManageBots", out var canManageBots) && canManageBots.IsBoolean)
            {
                user.BotCanManageBots = canManageBots.AsBoolean;
            }
        }

        if (userReadModel.IsDeleted == true)
        {
            return ToDeletedUser(user);
        }

        if (request.UserId == userReadModel.UserId)
        {
            user.Self = true;
        }

        // Disabled Fragment collectibles are visible to their owner only (the bot's owner, for a bot).
        // See https://corefork.telegram.org/api/fragment
        if (!user.Self && !user.BotCanEdit)
        {
            (user.Username, user.Usernames) = UsernameVectorBuilder.Build(userReadModel.Usernames,
                userReadModel.UserName, includeDisabled: false);
        }

        user.Status = userStatusCacheAppService.GetUserStatus(user.Id);
        // The read model is kept up to date by UserEmojiStatusUpdatedEvent, so it is the single
        // source of truth here; expired statuses and collectible decoration are handled by the resolver.
        if (userReadModel.EmojiStatusDocumentId is { } emojiStatusDocumentId)
        {
            user.EmojiStatus = emojiStatusResolver.Resolve(
                new EmojiStatus(
                    emojiStatusDocumentId,
                    userReadModel.EmojiStatusValidUntil,
                    userReadModel.EmojiStatusCollectibleId));
        }
        var contactType = contactHelper.GetContactType(myContactReadModel, targetUserContactReadModel);
        var photos = photoReadModels ?? [];
        SetUserProfilePhoto(userReadModel, user, photos);
        SetMutualContact(user, contactType);
        ApplyPrivacyToUser(request.UserId, userReadModel, user, photos, contactType, privacyReadModels);
        // Peers in the target's main blocklist cannot see the target's status or profile/fallback photo.
        // Personal contact photo (set by the viewer themselves) still overrides below.
        // See https://corefork.telegram.org/api/block
        if (!user.Self && blockedByOwnerIds != null && blockedByOwnerIds.Contains(userReadModel.UserId))
        {
            user.Status = new TUserStatusEmpty();
            user.Photo = null;
        }
        // Personal contact photo overrides any target profile/fallback photo (and sets contact name).
        SetContactPersonalProfilePhoto(user, photos, myContactReadModel);

        if (!user.Self)
        {
            // TDLib invariant: close_friend may only be set when user.contact is true.
            user.CloseFriend = myContactReadModel != null &&
                               closeFriendIds != null &&
                               closeFriendIds.Contains(userReadModel.UserId);
            if (storiesHiddenUserIds != null && storiesHiddenUserIds.Contains(userReadModel.UserId))
            {
                user.StoriesHidden = true;
            }
        }

        return user;
    }

    /// <summary>
    /// A deleted account, user or bot, is only <c>user{deleted, id, access_hash}</c> on prod: no name,
    /// username, phone or bot flags, which is what makes clients render it as <c>Deleted Account</c>.
    /// Bots are deleted through BotFather without an aggregate, so their read model may still hold a
    /// name; it must not leak here either. See https://corefork.telegram.org/constructor/user
    /// </summary>
    internal static TUser ToDeletedUser(TUser user)
    {
        user.Deleted = true;
        user.Self = false;
        user.Contact = false;
        user.Phone = null;
        user.FirstName = null;
        user.LastName = null;
        user.Photo = null;
        user.Status = null;
        user.EmojiStatus = null;
        user.Usernames = null;
        user.BotInfoVersion = null;
        user.BotChatHistory = false;
        user.BotNochats = false;
        user.BotInlinePlaceholder = null;
        user.Bot = false;
        user.Username = null;
        user.BotCanEdit = false;
        user.BotBusiness = false;
        user.BotHasMainApp = false;
        user.BotActiveUsers = null;
        user.BotVerificationIcon = null;
        user.Verified = false;
        user.Premium = false;
        user.Support = false;
        user.Fake = false;
        user.Scam = false;
        user.MutualContact = false;
        user.ContactRequirePremium = false;
        user.SendPaidMessagesStars = null;
        user.Color = null;
        user.ProfileColor = null;
        user.StoriesMaxId = null;

        return user;
    }

    /// <summary>
    /// The <a href="https://corefork.telegram.org/api/bots/verification">third-party verification</a>
    /// icon, read from the in-process snapshot: this runs for every user in every dialog list, search
    /// result and message batch, and several of those paths are synchronous.
    /// <para>
    /// A zero icon is left unset on purpose - <c>TUser.ComputeFlag</c> raises the flag on
    /// <c>HasValue</c> alone, so writing 0 would serialize a badge that does not exist.
    /// </para>
    /// </summary>
    private void ApplyBotVerificationIcon(TUser user)
    {
        var icon = botVerificationCache.GetUserIcon(user.Id);
        if (icon == 0)
        {
            return;
        }

        user.BotVerificationIcon = icon;
    }

    private void ApplyPrivacyToUserFull(long selfUserId,
        IUserFull userFull,
        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels,
        ContactType contactType,
        out bool profilePhotoHidden)
    {
        profilePhotoHidden = false;
        if (selfUserId == userFull.Id)
        {
            return;
        }

        var birthdayRuleEvaluated = false;
        foreach (var privacy in privacyReadModels ?? [])
        {
            switch (privacy.PrivacyType)
            {
                case PrivacyType.PhoneCall:
                    privacyHelper.ApplyPrivacy(privacy, _ =>
                    {
                        userFull.PhoneCallsAvailable = false;
                        userFull.PhoneCallsPrivate = false;
                    }, selfUserId, contactType);
                    break;

                case PrivacyType.ProfilePhoto:
                    var photoHidden = false;
                    privacyHelper.ApplyPrivacy(privacy,
                        _ =>
                        {
                            userFull.ProfilePhoto = null;
                            photoHidden = true;
                        },
                        selfUserId, contactType);
                    profilePhotoHidden = photoHidden;
                    break;

                case PrivacyType.VoiceMessages:
                    privacyHelper.ApplyPrivacy(privacy, _ => { userFull.VoiceMessagesForbidden = true; },
                        selfUserId, contactType);
                    break;
                case PrivacyType.About:
                    privacyHelper.ApplyPrivacy(privacy, _ => { userFull.About = null; }, selfUserId, contactType);
                    break;

                case PrivacyType.Birthday:
                    birthdayRuleEvaluated = true;
                    privacyHelper.ApplyPrivacy(privacy, _ =>
                    {
                        userFull.Birthday = null;
                    }, selfUserId, contactType);
                    break;
            }
        }

        // Documented Telegram default for inputPrivacyKeyBirthday is "only contacts".
        // See https://corefork.telegram.org/api/profile#birthday
        if (!birthdayRuleEvaluated && contactType is not (ContactType.Mutual or ContactType.ContactOfTargetUser))
        {
            userFull.Birthday = null;
        }
    }


    private void ApplyPrivacyToUser(long selfUserId, IUserReadModel userReadModel, TUser user,
        Dictionary<long, IPhotoReadModel> photos, ContactType contactType,
        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels)
    {
        if (selfUserId == userReadModel.UserId)
        {
            return;
        }

        photos.TryGetValue(userReadModel.FallbackPhotoId ?? 0, out var fallbackPhotoReadModel);
        var phoneNumberRuleEvaluated = false;

        foreach (var privacy in privacyReadModels ?? [])
        {
            switch (privacy.PrivacyType)
            {
                case PrivacyType.StatusTimestamp:
                    privacyHelper.ApplyPrivacy(privacy,
                        _ => PrivacyMaskingHelper.HideStatusTimestamp(user),
                        selfUserId,
                        contactType);
                    break;
                case PrivacyType.ProfilePhoto:
                    privacyHelper.ApplyPrivacy(privacy,
                        _ => user.Photo = photoLayeredService.GetConverter(Layers.LayerLatest)
                            .ToProfilePhoto(fallbackPhotoReadModel), selfUserId,
                        contactType);
                    break;
                case PrivacyType.PhoneNumber:
                    phoneNumberRuleEvaluated = true;
                    privacyHelper.ApplyPrivacy(privacy, _ => user.Phone = null, selfUserId, contactType);
                    break;
            }
        }

        // The phone number used to be cleared unconditionally for anyone who was not a mutual
        // contact, which made an explicit "phone number: everybody" rule have no effect. The
        // rule above now decides; when the user never set one we fall back to Telegram's
        // documented default for this key (allowContacts) instead of the old mutual-only rule.
        if (!phoneNumberRuleEvaluated && contactType is not (ContactType.Mutual or ContactType.ContactOfTargetUser))
        {
            user.Phone = null;
        }
    }


    private static void SetMutualContact(TUser user, ContactType contactType)
    {
        user.MutualContact = contactType == ContactType.Mutual;
    }

    private void SetContactPersonalProfilePhoto(TUser user, Dictionary<long, IPhotoReadModel> photos,
        IContactReadModel? contactReadModel)
    {
        if (contactReadModel != null)
        {
            user.Contact = true;
            user.FirstName = contactReadModel.FirstName;
            user.LastName = contactReadModel.LastName;

            if (contactReadModel.PhotoId != null)
            {
                if (photos.TryGetValue(contactReadModel.PhotoId.Value, out var photoReadModel))
                {
                    user.Photo = photoLayeredService.GetConverter(Layers.LayerLatest).ToProfilePhoto(photoReadModel);
                    if (user.Photo is TUserProfilePhoto profilePhoto)
                    {
                        profilePhoto.Personal = true;
                    }
                }
            }
        }
    }

    private void SetUserProfilePhoto(IUserReadModel userReadModel,
        TUser user, Dictionary<long, IPhotoReadModel> photoReadModels)
    {
        if (userReadModel.ProfilePhotoId != null)
        {
            if (photoReadModels.TryGetValue(userReadModel.ProfilePhotoId.Value, out var photoReadModel))
            {
                user.Photo = photoLayeredService.GetConverter(Layers.LayerLatest).ToProfilePhoto(photoReadModel);
            }
        }
    }
}
