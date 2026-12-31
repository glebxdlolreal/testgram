using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Stories;
using IChannelParticipant = MyTelegram.Schema.IChannelParticipant;
using IChatFull = MyTelegram.Schema.IChatFull;
using TChannelParticipant = MyTelegram.Schema.Channels.TChannelParticipant;
using TChatFull = MyTelegram.Schema.Messages.TChatFull;

using MyTelegram.Converters.Mappers;

namespace MyTelegram.Messenger.Converters.ConverterServices;

public class ChatConverterService(
    IQueryProcessor queryProcessor,
    IPhotoAppService photoAppService,
    IChannelAppService channelAppService,
    IAccessHashHelper2 accessHashHelper2,
    ILayeredService<IChannelConverter> channelLayeredService,
    ILayeredService<IPhotoConverter> photoLayeredService,
    ILayeredService<IChannelFullConverter> channelFullLayeredService,
    ILayeredService<IChannelParticipantConverter> channelParticipantLayeredService,
    ILayeredService<IChannelParticipantSelfConverter> channelParticipantSelfLayeredService,
    ILayeredService<IPeerNotifySettingsConverter> peerNotifySettingsLayeredService,
    ILayeredService<IChatAdminRightsConverter> chatAdminRightsLayeredService,
    IChatInviteExportedConverterService chatInviteExportedConverterService,
    ILayeredService<IEmojiStatusConverter> emojiStatusLayeredService,
    IEmojiStatusResolver emojiStatusResolver,
    ILayeredService<IChatBannedRightsConverter> chatBannedRightsLayeredService,
    IBotVerificationCache botVerificationCache,
    IChannelBoostLevelCache channelBoostLevelCache,
    IMongoDatabase mongoDatabase,
    ILogger<ChatConverterService> logger)
    : IChatConverterService, ITransientDependency
{
    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");
    private readonly IMongoCollection<BsonDocument> _storyHiddenCollection =
        mongoDatabase.GetCollection<BsonDocument>("story_hidden_peers");

    public async Task<IChat> GetChannelAsync(IRequestWithAccessHashKeyId request, long channelId,
        bool checkChannelMember, bool? channelMemberIsLeft, bool throwIfNotFound = true)
    {
        var channelReadModel = throwIfNotFound
            ? await channelAppService.GetAsync(channelId)
            : await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null)
        {
            if (throwIfNotFound)
            {
                throw new RpcException(RpcErrors.RpcErrors400.ChannelInvalid);
            }

            return null!;
        }

        IChannelMemberReadModel? channelMemberReadModel = null;
        if (checkChannelMember && channelMemberIsLeft == null)
        {
            channelMemberReadModel =
                await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, request.UserId));
        }

        var photoReadModel = await photoAppService.GetAsync(channelReadModel.PhotoId);
        await botVerificationCache.EnsureFreshAsync();
        await channelBoostLevelCache.EnsureFreshAsync();

        return await ToChannelResponseAsync(request, channelReadModel, photoReadModel, channelMemberReadModel,
            channelMemberIsLeft);
    }

    public async Task<List<IChat>> GetChannelListAsync(IRequestWithAccessHashKeyId request,
        List<long> channelIds,
        IReadOnlyCollection<IChannelMemberReadModel>? channelMemberReadModels = null)
    {
        if (channelIds.Count == 0)
        {
            return [];
        }

        var channelReadModels = await channelAppService.GetListAsync(channelIds);
        var photoReadModels = await photoAppService.GetPhotosAsync(channelReadModels);
        // Auxiliary responses also refresh the client's cached channel. Null means not loaded.
        channelMemberReadModels ??= await queryProcessor.ProcessAsync(
            new GetChannelMemberListByChannelIdListQuery(request.UserId, channelIds));
        await botVerificationCache.EnsureFreshAsync();
        await channelBoostLevelCache.EnsureFreshAsync();

        return await ToChannelListResponseAsync(request, channelReadModels, photoReadModels, channelMemberReadModels);
    }

    public async Task<IChat> ToChannelResponseAsync(IRequestWithAccessHashKeyId request,
        IChannelReadModel channelReadModel, IPhotoReadModel? photoReadModel,
        IChannelMemberReadModel? channelMemberReadModel, bool? channelMemberIsLeft)
    {
        var chat = ToChannelCore(request, channelReadModel, photoReadModel, channelMemberReadModel,
            channelMemberIsLeft);
        await ApplyChannelDecorationsAsync(request, [chat]);
        return chat;
    }

    public async Task<List<IChat>> ToChannelListResponseAsync(IRequestWithAccessHashKeyId request,
        IReadOnlyCollection<IChannelReadModel> channelReadModels, IReadOnlyCollection<IPhotoReadModel> photoReadModels,
        IReadOnlyCollection<IChannelMemberReadModel>? channelMemberReadModels,
        IReadOnlyCollection<long>? joinedChannelIds = null)
    {
        var chats = ToChannelList(request, channelReadModels, photoReadModels, channelMemberReadModels,
            joinedChannelIds);
        await ApplyChannelDecorationsAsync(request, chats);
        return chats;
    }

    public async Task ApplyChannelDecorationsAsync(IRequestWithAccessHashKeyId request, IEnumerable<IChat> chats)
    {
        var channels = chats.OfType<TChannel>().ToArray();
        if (channels.Length == 0) return;

        var newsRows = await mongoDatabase.GetCollection<BsonDocument>("user_channel_news")
            .Find(Builders<BsonDocument>.Filter.In("_id", channels.Select(c => $"{request.UserId}:{c.Id}")) &
                  Builders<BsonDocument>.Filter.Eq("in_news", true))
            .Project(Builders<BsonDocument>.Projection.Include("channel_id")).ToListAsync();
        var enabledInNews = newsRows.Select(row => row["channel_id"].ToInt64()).ToHashSet();
        var pinnedByChannel = new Dictionary<long, int>();
        try
        {
            var pinnedRows = await mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel")
                .Find(Builders<BsonDocument>.Filter.In("OwnerPeerId", channels.Select(c => c.Id)) &
                      Builders<BsonDocument>.Filter.Eq("Pinned", true))
                .SortByDescending(message => message["MessageId"])
                .Project(Builders<BsonDocument>.Projection.Include("OwnerPeerId").Include("MessageId"))
                .ToListAsync();
            foreach (var row in pinnedRows)
            {
                pinnedByChannel.TryAdd(row["OwnerPeerId"].ToInt64(), row["MessageId"].ToInt32());
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load pinned message ids for channel response");
        }

        ApplyChannelDecorations(channels, enabledInNews, pinnedByChannel);
    }

    internal static void ApplyChannelDecorations(IEnumerable<TChannel> channels,
        IReadOnlySet<long> enabledInNews, IReadOnlyDictionary<long, int> pinnedByChannel)
    {
        foreach (var channel in channels)
        {
            channel.InNews = enabledInNews.Contains(channel.Id);
            channel.PinnedMsgId = pinnedByChannel.TryGetValue(channel.Id, out var pinnedMessageId)
                ? pinnedMessageId
                : null;
        }
    }

    public async Task<IChatFull> GetChannelFullAsync(IRequestWithAccessHashKeyId request, long channelId,
        IPeerNotifySettingsReadModel? peerNotifySettingsReadModel = null,
        IChatInviteReadModel? chatInviteReadModel = null)
    {
        var channelReadModel = await channelAppService.GetAsync(channelId);
        var channelFullReadModel = await channelAppService.GetChannelFullAsync(channelId);
        if (channelReadModel == null || channelFullReadModel == null)
        {
            throw new RpcException(RpcErrors.RpcErrors400.ChannelInvalid);
        }

        var photoReadModel = await photoAppService.GetAsync(channelReadModel.PhotoId);
        return ToChannelFull(request, channelReadModel, photoReadModel, channelFullReadModel,
            peerNotifySettingsReadModel, chatInviteReadModel);
    }

    public async Task<Schema.Channels.IChannelParticipant> ToChannelParticipantAsync(
        IRequestWithAccessHashKeyId request,
        IChannelReadModel channelReadModel,
        IPhotoReadModel? photoReadModel,
        IChannelMemberReadModel channelMemberReadModel,
        IChannelMemberReadModel? viewerMembership,
        IUser user
    )
    {
        var participant = ToChannelParticipantCore(request, channelReadModel, channelMemberReadModel);
        var channel = await ToChannelResponseAsync(request, channelReadModel, photoReadModel, viewerMembership, null);
        return new TChannelParticipant
        {
            Chats = new TVector<IChat>(channel),
            Participant = participant,
            Users = new TVector<IUser>(user)
        };
    }

    public IChat ToChannel(IRequestWithAccessHashKeyId request, IChannelReadModel channelReadModel, IPhotoReadModel? photoReadModel,
        IChannelMemberReadModel? channelMemberReadModel, bool? channelMemberIsLeft)
    {
        return ToChannelCore(request, channelReadModel, photoReadModel, channelMemberReadModel, channelMemberIsLeft);
    }

    public List<IChat> ToChannelList(IRequestWithAccessHashKeyId request, IReadOnlyCollection<IChannelReadModel> channelReadModels,
        IReadOnlyCollection<IPhotoReadModel> photoReadModels,
        IReadOnlyCollection<IChannelMemberReadModel>? channelMemberReadModels,
        IReadOnlyCollection<long>? joinedChannelIds = null)
    {
        var channels = new List<IChat>();
        var channelMembers = channelMemberReadModels?.ToDictionary(k => k.ChannelId) ?? [];
        var photos = photoReadModels.ToDictionary(k => k.PhotoId);
        foreach (var channelReadModel in channelReadModels)
        {
            photos.TryGetValue(channelReadModel.PhotoId ?? 0, out var photoReadModel);
            channelMembers.TryGetValue(channelReadModel.ChannelId, out var channelMemberReadModel);

            var channel = ToChannelCore(request, channelReadModel, photoReadModel, channelMemberReadModel,
                !joinedChannelIds?.Contains(channelReadModel.ChannelId));

            channels.Add(channel);
        }

        return channels;
    }

    public async Task<IChannelParticipants> ToChannelParticipantsAsync(IRequestWithAccessHashKeyId request, IChannelReadModel channelReadModel,
        IPhotoReadModel? photoReadModel,
        //IReadOnlyCollection<IChatAdminReadModel>? chatAdminReadModels,
        int participantCount,
        IReadOnlyCollection<IChannelMemberReadModel> channelMemberReadModels, IEnumerable<IUser> users,
        DeviceType deviceType, bool forceNotLeft)
    {
        var channelMemberReadModel = channelMemberReadModels.FirstOrDefault(p => p.UserId == request.UserId);
        var channelMemberIsLeft = true;
        if (channelMemberReadModel == null)
        {
            if (forceNotLeft)
            {
                channelMemberIsLeft = false;
            }
        }
        else
        {
            channelMemberIsLeft = channelMemberReadModel.Left;
        }

        var channel = await ToChannelResponseAsync(
            request,
            channelReadModel,
            photoReadModel,
            channelMemberReadModel,
            channelMemberIsLeft);

        //if (channelReadModel.Broadcast)
        //{
        //    if (request.UserId != channelReadModel.CreatorId)
        //    {
        //        chatAdminReadModels = [];
        //    }
        //}

        var participants =
            ToChannelParticipantsCore(request, channelReadModel, [], channelMemberReadModels);

        return new TChannelParticipants
        {
            Chats = new TVector<IChat>(channel),
            Count = participantCount,//channelReadModel.ParticipantsCount ?? participants.Count,
            Participants = [.. participants],
            Users = [.. users]
        };
    }

    public Schema.Messages.IChatFull ToChannelFull(
        IRequestWithAccessHashKeyId request,
        IChannelReadModel channelReadModel,
        IPhotoReadModel? photoReadModel,
        IChannelFullReadModel channelFullReadModel,
        IChannelMemberReadModel? channelMemberReadModel,
        IPeerNotifySettingsReadModel peerNotifySettingsReadModel,
        IChatInviteReadModel? chatInviteReadModel = null
    )
    {
        var channel = ToChannel(request, channelReadModel, photoReadModel, channelMemberReadModel, null);
        if (channel is TChannel tChannel)
        {
            tChannel.ParticipantsCount = null;
        }

        var fullChat = ToChannelFull(
            request,
            channelReadModel,
            photoReadModel,
            channelFullReadModel,
            peerNotifySettingsReadModel,
            chatInviteReadModel
        );

        var chatFull = new TChatFull
        {
            Chats = new TVector<IChat>(channel),
            FullChat = fullChat,
            Users = []
        };

        return chatFull;
    }

    private IChat ToChannelCore(IRequestWithAccessHashKeyId request, IChannelReadModel channelReadModel,
        IPhotoReadModel? photoReadModel,
        IChannelMemberReadModel? channelMemberReadModel,
        bool? channelMemberIsLeft
    )
    {
        var accessHash = 0L;
        if (request.AccessHashKeyId != 0)
        {
            accessHash = accessHashHelper2.GenerateAccessHash(request.UserId, request.AccessHashKeyId,
                 channelReadModel.ChannelId, AccessHashType.Channel);
        }
        if (channelReadModel.IsDeleted)
        {
            return new TChannelForbidden
            {
                Broadcast = channelReadModel.Broadcast,
                AccessHash = accessHash,
                Id = channelReadModel.ChannelId,
                Title = channelReadModel.Title,
                Megagroup = channelReadModel.MegaGroup
            };
        }

        // A ban with an until_date that has expired no longer hides the channel from the user.
        if (channelMemberReadModel is { Kicked: true } &&
            BannedRightsHelper.IsCurrentlyKicked(channelMemberReadModel, DateTime.UtcNow.ToTimestamp()))
        {
            return new TChannelForbidden
            {
                Broadcast = channelReadModel.Broadcast,
                AccessHash = accessHash,
                Id = channelReadModel.ChannelId,
                Title = channelReadModel.Title,
                Megagroup = channelReadModel.MegaGroup,
                UntilDate = channelMemberReadModel.UntilDate
            };
        }

        var channel = channelLayeredService.GetConverter(Layers.LayerLatest).ToChannel(channelReadModel);
        channel.Creator = channelReadModel.CreatorId == request.UserId;
        channel.Photo = photoLayeredService.GetConverter(Layers.LayerLatest).ToChatPhoto(photoReadModel);
        channel.EmojiStatus = emojiStatusResolver.Resolve(channelReadModel.EmojiStatus);
        channel.Left = false;
        channel.AccessHash = accessHash;

        if (!channel.Creator)
        {
            // Disabled Fragment collectibles are visible to the owner only.
            // See https://corefork.telegram.org/api/fragment
            (channel.Username, channel.Usernames) = UsernameVectorBuilder.Build(channelReadModel.Usernames,
                channelReadModel.UserName, includeDisabled: false);
        }

        channel.Forum = channelReadModel.Forum;
        channel.ForumTabs = channelReadModel.ForumTabs;
        // subscription_until_date describes the *requesting user's* Star subscription, so it
        // comes from their membership rather than from the channel itself.
        channel.SubscriptionUntilDate = channelMemberReadModel?.SubscriptionUntilDate;
        ApplyBoostLevel(channel, channelReadModel);
        ApplyBotVerificationIcon(channel);
        ApplyStoriesInfo(channel, request);

        if (channelMemberIsLeft.HasValue)
        {
            channel.Left = channelMemberIsLeft.Value;
        }
        else
        {
            if (channelMemberReadModel == null || channelMemberReadModel.Left)
            {
                channel.Left = true;
            }
        }

        // A restriction with an until_date that has already passed no longer applies, so it must
        // not be reported to the client either.
        var effectiveBannedRights = BannedRightsHelper.GetEffectiveBannedRights(channelMemberReadModel,
            DateTime.UtcNow.ToTimestamp());
        if (effectiveBannedRights != null)
        {
            channel.BannedRights = chatBannedRightsLayeredService.GetConverter(Layers.LayerLatest)
                .ToChatBannedRights(effectiveBannedRights);
        }

        if (channel.Creator)
        {
            channel.AdminRights = chatAdminRightsLayeredService.GetConverter(Layers.LayerLatest)
                .ToChatAdminRights(ChatAdminRights.GetCreatorRights());
            channel.Left = false;
        }
        else
        {
            if (channel.BannedRights == null)
            {
                var admin = channelReadModel.AdminList.FirstOrDefault(p => p.UserId == request.UserId);
                channel.AdminRights = admin != null
                    ? chatAdminRightsLayeredService.GetConverter(Layers.LayerLatest)
                        .ToChatAdminRights(admin.AdminRights)
                    : null;
            }
        }

        return channel;
    }

    /// <summary>
    /// Sets <c>channel.level</c> from the live boost level cache (falling back to the read model
    /// before initial load). Level 0 is left unset (<c>null</c>) because <c>TChannel.ComputeFlag</c>
    /// raises <c>flags2.10</c> whenever <c>HasValue</c> is true.
    /// </summary>
    private void ApplyBoostLevel(TChannel channel, IChannelReadModel channelReadModel)
    {
        var level = channelBoostLevelCache.TryGetLevel(channelReadModel.ChannelId)
            ?? channelReadModel.Level
            ?? 0;
        channel.Level = level > 0 ? level : null;
    }

    /// <summary>
    /// The <a href="https://corefork.telegram.org/api/bots/verification">third-party verification</a>
    /// icon, read from the in-process snapshot rather than from MongoDB: this runs for every channel
    /// in every dialog list.
    /// <para>
    /// A zero icon is left unset on purpose - <c>TChannel.ComputeFlag</c> raises the flag on
    /// <c>HasValue</c> alone, so writing 0 would serialize a badge that does not exist.
    /// </para>
    /// </summary>
    private void ApplyBotVerificationIcon(TChannel channel)
    {
        var icon = botVerificationCache.GetChannelIcon(channel.Id);
        if (icon == 0)
        {
            return;
        }

        channel.BotVerificationIcon = icon;
    }

    /// <summary>
    /// Sets the channel's <a href="https://corefork.telegram.org/api/stories">stories</a> summary, so
    /// clients know whether to draw a story ring on the channel and where the unread boundary is.
    /// Without this, channel stories never appear in the chat list.
    /// </summary>
    private void ApplyStoriesInfo(TChannel channel, IRequestWithAccessHashKeyId request)
    {
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var latest = _storyCollection
            .Find(Builders<StoryDocument>.Filter.And(
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, channel.Id),
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, StoryHelper.PeerTypeChannel),
                Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
                Builders<StoryDocument>.Filter.Lte(s => s.Date, currentTime),
                Builders<StoryDocument>.Filter.Gte(s => s.ExpireDate, currentTime)))
            .SortByDescending(s => s.StoryId)
            .Limit(1)
            .FirstOrDefault();

        if (latest == null)
        {
            channel.StoriesUnavailable = true;
            return;
        }

        channel.StoriesMaxId = new TRecentStory
        {
            MaxId = latest.StoryId,
            Live = latest.IsLive
        };

        // Match on the (peerId, peerType) pair: channel ids and user ids come from separate sequences
        // and do collide, so a peerId-only filter would report a channel as hidden because the caller
        // hid a user with the same numeric id. Rows written before peerType existed are user rows only,
        // so requiring the channel type here loses nothing.
        var hidden = _storyHiddenCollection
            .Find(Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("userId", request.UserId),
                Builders<BsonDocument>.Filter.Eq("peerId", channel.Id),
                Builders<BsonDocument>.Filter.Eq("peerType", StoryHelper.PeerTypeChannel),
                Builders<BsonDocument>.Filter.Eq("hidden", true)))
            .Any();

        channel.StoriesHidden = hidden;
    }

    public IChatFull ToChannelFull(IRequestWithAccessHashKeyId request,
        IChannelReadModel channelReadModel,
        IPhotoReadModel? photoReadModel,
        IChannelFullReadModel channelFullReadModel,
        //IChannelMemberReadModel? channelMemberReadModel,
        IPeerNotifySettingsReadModel? peerNotifySettingsReadModel = null,
        IChatInviteReadModel? chatInviteReadModel = null
    )
    {
        if (channelReadModel == null || channelFullReadModel == null)
        {
            throw new RpcException(RpcErrors.RpcErrors400.ChannelInvalid);
        }

        var channelFull = channelFullLayeredService.GetConverter(Layers.LayerLatest)
            .ToChannelFull(channelFullReadModel);
        channelFull.ChatPhoto = photoLayeredService.GetConverter(Layers.LayerLatest)
            .ToPhoto(photoReadModel);
        channelFull.NotifySettings = peerNotifySettingsLayeredService.GetConverter(Layers.LayerLatest)
            .ToPeerNotifySettings(peerNotifySettingsReadModel);
        channelFull.Pts = channelReadModel.Pts;
        channelFull.ParticipantsCount = channelReadModel.ParticipantsCount;
        channelFull.BotInfo = [];
        if (channelFull is TChannelFull tChannelFull)
        {
            tChannelFull.PaidMediaAllowed = channelReadModel.Broadcast && !channelReadModel.IsMonoforum;
            tChannelFull.StargiftsAvailable = channelReadModel.Broadcast && !channelReadModel.IsMonoforum;
            tChannelFull.PaidReactionsAvailable = channelReadModel.PaidReactionsEnabled;
            if (!channelReadModel.IsMonoforum &&
                (channelReadModel.CreatorId == request.UserId ||
                 channelReadModel.AdminList.Any(p => p.UserId == request.UserId)))
            {
                // Clients show the Monetization/Stars balance UI only when these
                // channelFull capability flags are present.
                // TON ad revenue (can_view_revenue) applies to broadcast channels only;
                // Stars revenue (can_view_stars_revenue) applies to broadcast channels and megagroups.
                tChannelFull.CanViewStarsRevenue = true;
                tChannelFull.CanViewRevenue = channelReadModel.Broadcast;

                // Same gate as StatsAccessController.ResolveChannelForStatsAsync: without this flag
                // official clients never surface the Statistics entry point at all.
                tChannelFull.CanViewStats = true;
            }
        }
        if (channelFullReadModel.RecentRequesters?.Count > 0 &&
            channelReadModel.AdminList.Any(p => p.UserId == request.UserId))
        {
            channelFull.RequestsPending = channelFullReadModel.RequestsPending;
            channelFull.RecentRequesters = [.. channelFullReadModel.RecentRequesters];
        }

        // Only creator and channel admin can view participants list for broadcast
        if (channelReadModel.Broadcast)
        {
            if (channelReadModel.CreatorId == request.UserId ||
                channelReadModel.AdminList.FirstOrDefault(p => p.UserId == request.UserId) != null)
            {
                channelFull.CanViewParticipants = true;
            }
            else
            {
                channelFull.CanViewParticipants = false;
            }
        }

        if (request.UserId == MyTelegramConsts.LeftChannelUid)
        {
            channelFull.CanViewParticipants = false;
            channelFull.CanSetUsername = false;
        }

        if (channelReadModel.CreatorId == request.UserId)
        {
            channelFull.CanSetUsername = true;
            channelFull.CanDeleteChannel = true;
        }

        // SlowmodeNextSendDate is per-user (and bypassed by admins & boosters meeting boosts_unrestrict),
        // so GetFullChannelHandler populates it via ISlowModeTracker rather than from the single-slot
        // channelReadModel.LastSendDate field.

        if (chatInviteReadModel != null && channelReadModel.AdminList.Any(p => p.UserId == request.UserId))
        {
            channelFull.ExportedInvite = chatInviteExportedConverterService.ToExportedChatInvite(chatInviteReadModel);
        }

        if (channelFull.Call != null)
        {
            channelFull.GroupcallDefaultJoinAs = new TPeerUser
            {
                UserId = request.UserId
            };
        }

        if (!channelReadModel.Broadcast && channelReadModel.CreatorId == request.UserId)
        {
            channelFull.CanSetStickers = true;
        }

        var anonymouseAdminCount = channelReadModel.AdminList.Count(p => p.AdminRights.Anonymous);
        if (channelFull.ParticipantsCount != null)
        {
            channelFull.ParticipantsCount -= anonymouseAdminCount;
            if (channelFull.ParticipantsCount < 0)
            {
                channelFull.ParticipantsCount = 0;
            }
        }

        return channelFull;
    }

    private bool IsAnonymousAdmin(int adminRights)
    {
        return (adminRights & (1 << 10)) != 0;
    }

    private IReadOnlyList<IChannelParticipant> ToChannelParticipantsCore(
        IRequestWithAccessHashKeyId request,
        IChannelReadModel channelReadModel,
        //IPhotoReadModel? photoReadModel,
        IReadOnlyCollection<IChatAdminReadModel>? chatAdminReadModels,
        IReadOnlyCollection<IChannelMemberReadModel> channelMemberReadModels
    )
    {
        var participants = new List<IChannelParticipant>();
        var selfUserId = request.UserId;
        //foreach (var chatAdminReadModel in chatAdminReadModels ?? [])
        //{
        //    participants.Add(ToChatParticipantAdmin(request, chatAdminReadModel));
        //}

        foreach (var channelMemberReadModel in channelMemberReadModels)
        {
            if (
                (channelReadModel.Broadcast || channelReadModel.HasLink) &&
                channelMemberReadModel.UserId == channelReadModel.CreatorId &&
                selfUserId != channelReadModel.CreatorId)
            {
                continue;
            }

            participants.Add(ToChannelParticipantCore(request, channelReadModel, channelMemberReadModel));
        }

        return participants;
    }

    protected virtual IChannelParticipant ToChatParticipantAdmin(IRequestWithAccessHashKeyId request,
        IChatAdminReadModel chatAdminReadModel)
    {
        if (chatAdminReadModel.IsCreator)
        {
            return new TChannelParticipantCreator
            {
                AdminRights = ChatAdminRights.GetCreatorRights().ToChatAdminRights(),
                Rank = chatAdminReadModel.Rank,
                UserId = chatAdminReadModel.UserId
            };
        }

        return new TChannelParticipantAdmin
        {
            Date = chatAdminReadModel.Date,
            InviterId = chatAdminReadModel.PromotedBy,
            UserId = chatAdminReadModel.UserId,
            CanEdit = chatAdminReadModel.CanEdit,
            AdminRights = chatAdminReadModel.AdminRights.ToChatAdminRights(),
            PromotedBy = chatAdminReadModel.PromotedBy,
            Self = request.UserId == chatAdminReadModel.UserId,
            Rank = chatAdminReadModel.Rank
        };
    }

    private IChannelParticipant ToChannelParticipantCore(
        IRequestWithAccessHashKeyId request,
        IChannelReadModel channelReadModel,
        //IPhotoReadModel? photoReadModel,
        IChannelMemberReadModel channelMemberReadModel
    )
    {
        // Once the until_date of the restriction has passed the member is a normal participant again.
        var effectiveBannedRights = BannedRightsHelper.GetEffectiveBannedRights(channelMemberReadModel,
            DateTime.UtcNow.ToTimestamp());
        if (effectiveBannedRights != null &&
            (channelMemberReadModel.Kicked ||
             (channelMemberReadModel.BannedRights != ChatBannedRights.CreateDefaultBannedRights().ToIntValue() &&
              !channelMemberReadModel.Left)))
        {
            return new TChannelParticipantBanned
            {
                BannedRights = effectiveBannedRights.ToChatBannedRights(),
                Date = channelMemberReadModel.Date,
                Peer = new TPeerUser { UserId = channelMemberReadModel.UserId },
                KickedBy = channelMemberReadModel.KickedBy,
                Left = false,
                // A restriction does not wipe the tag. See https://corefork.telegram.org/api/rank
                Rank = string.IsNullOrEmpty(channelMemberReadModel.Rank) ? null : channelMemberReadModel.Rank
            };
        }

        if (channelMemberReadModel.Left)
        {
            return new TChannelParticipantLeft { Peer = new TPeerUser { UserId = channelMemberReadModel.UserId } };
        }

        if (channelMemberReadModel.UserId == channelReadModel.CreatorId)
        {
            var creatorRights = ChatAdminRights.GetCreatorRights();
            creatorRights.Anonymous = new ChatAdminRights(channelMemberReadModel.AdminRights).Anonymous;
            return new TChannelParticipantCreator
            {
                UserId = channelMemberReadModel.UserId,
                AdminRights = creatorRights.ToChatAdminRights(),
                // No tag means no flag at all: clients then fall back to showing "Owner".
                // See https://corefork.telegram.org/api/rank
                Rank = string.IsNullOrEmpty(channelMemberReadModel.Rank) ? null : channelMemberReadModel.Rank
            };
        }

        //var admin = channelReadModel.AdminList.FirstOrDefault(p => p.UserId == channelMemberReadModel.UserId);
        //if (admin != null)
        if (channelMemberReadModel.IsAdmin)
        {
            var isSelf = channelMemberReadModel.UserId == request.UserId;
            return new TChannelParticipantAdmin
            {
                //AdminRights = admin.AdminRights.ToChatAdminRights(),
                AdminRights = new ChatAdminRights(channelMemberReadModel.AdminRights).ToChatAdminRights(),
                Date = channelMemberReadModel.Date,
                InviterId = isSelf ? channelMemberReadModel.InviterId : null,
                // No tag means no flag at all: clients then show the default "Admin" label.
                // See https://corefork.telegram.org/api/rank
                Rank = string.IsNullOrEmpty(channelMemberReadModel.Rank) ? null : channelMemberReadModel.Rank,
                UserId = channelMemberReadModel.UserId,
                Self = isSelf,
                CanEdit = channelMemberReadModel.CanEdit || channelReadModel.CreatorId == request.UserId,
                PromotedBy = channelMemberReadModel.PromotedBy ?? 0
            };
        }

        return channelParticipantLayeredService.GetConverter(Layers.LayerLatest).ToChatParticipant(channelMemberReadModel);
    }
}
