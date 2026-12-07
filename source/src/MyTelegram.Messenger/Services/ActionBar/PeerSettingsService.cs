using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Schema;
using TPeerSettings = MyTelegram.Schema.TPeerSettings;

namespace MyTelegram.Messenger.Services.ActionBar;

public sealed record PeerSettingsResult(
    TPeerSettings Settings,
    List<IUser> Users,
    List<IChat> Chats);

/// <summary>
/// Single source of truth for building <c>peerSettings#f47741f7</c> (used by
/// <c>messages.getPeerSettings</c>, <c>users.getFullUser</c>, and <c>updatePeerSettings</c> pushes)
/// according to https://corefork.telegram.org/api/action-bar and TDLib <c>DialogActionBar</c> invariants.
/// </summary>
public interface IPeerSettingsService
{
    Task<PeerSettingsResult> BuildAsync(IRequestWithAccessHashKeyId request, Peer peer, int layer = 0);

    Task<PeerSettingsResult> BuildForOwnerAsync(long ownerUserId, long accessHashKeyId, Peer peer, int layer = 0);

    Task PushUpdateAsync(long ownerUserId, Peer peer, long excludeAuthKeyId = 0, int layer = 0);

    /// <summary>
    /// Returns whether <paramref name="viewerUserId"/> is currently allowed to see
    /// <paramref name="ownerUserId"/>'s phone number under <see cref="PrivacyType.PhoneNumber"/>.
    /// </summary>
    Task<bool> IsPhoneVisibleToAsync(long ownerUserId, long viewerUserId);
}

public sealed class PeerSettingsService(
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IBlockCacheAppService blockCacheAppService,
    IPeerSettingsAppService legacyPeerSettingsAppService,
    IPeerSettingsStateStore stateStore,
    IPaidMessagesPolicyService paidMessagesPolicy,
    IBusinessBotNotifier businessBotNotifier,
    IPrivacyAppService privacyAppService,
    IPrivacyHelper privacyHelper,
    IUserConverterService userConverterService,
    IUserAccessHashKeyCache userAccessHashKeyCache,
    IObjectMessageSender objectMessageSender,
    IMongoDatabase mongoDatabase)
    : IPeerSettingsService, ITransientDependency
{
    private const int RequestChatMaxAgeSeconds = 7 * 24 * 60 * 60;
    private const int RecentJoinRequestLimit = 20;
    private const int InviteMembersMaxAgeSeconds = 7 * 24 * 60 * 60;
    private const int InviteMembersMaxParticipants = 5;

    public Task<PeerSettingsResult> BuildAsync(IRequestWithAccessHashKeyId request, Peer peer, int layer = 0)
    {
        return BuildForOwnerAsync(request.UserId, request.AccessHashKeyId, peer, layer);
    }

    public async Task<PeerSettingsResult> BuildForOwnerAsync(long ownerUserId, long accessHashKeyId, Peer peer, int layer = 0)
    {
        if (ownerUserId <= 0 ||
            peer.PeerType == PeerType.Self ||
            peer.PeerId == ownerUserId ||
            peer.PeerId == MyTelegramConsts.NotificationServiceUserId ||
            PeerKindHelper.IsSystemUserId(ownerUserId))
        {
            return EmptyResult();
        }

        return peer.PeerType switch
        {
            PeerType.User => await BuildUserPeerSettingsAsync(ownerUserId, accessHashKeyId, peer.PeerId, layer),
            PeerType.Channel or PeerType.Chat => await BuildChannelPeerSettingsAsync(ownerUserId, peer.PeerId),
            _ => EmptyResult()
        };
    }

    public async Task PushUpdateAsync(long ownerUserId, Peer peer, long excludeAuthKeyId = 0, int layer = 0)
    {
        if (ownerUserId <= 0 || peer.PeerId <= 0 || peer.PeerType == PeerType.Self || peer.PeerId == ownerUserId)
        {
            return;
        }

        var accessHashKeyId = await userAccessHashKeyCache.GetAsync(ownerUserId) ?? 0;
        var built = await BuildForOwnerAsync(ownerUserId, accessHashKeyId, peer, layer);

        IPeer tlPeer = peer.PeerType switch
        {
            PeerType.Channel => new TPeerChannel { ChannelId = peer.PeerId },
            PeerType.Chat => new TPeerChat { ChatId = peer.PeerId },
            _ => new TPeerUser { UserId = peer.PeerId }
        };

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdatePeerSettings
            {
                Peer = tlPeer,
                Settings = built.Settings
            }),
            Users = new TVector<IUser>(built.Users),
            Chats = new TVector<IChat>(built.Chats),
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Seq = 0
        };

        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, ownerUserId),
            updates,
            excludeAuthKeyId: excludeAuthKeyId == 0 ? null : excludeAuthKeyId);
    }

    public async Task<bool> IsPhoneVisibleToAsync(long ownerUserId, long viewerUserId)
    {
        if (ownerUserId == viewerUserId)
        {
            return true;
        }

        var contacts = await queryProcessor.ProcessAsync(
            new GetContactListBySelfIdAndTargetUserIdQuery(ownerUserId, viewerUserId));
        var isTargetMyContact = contacts?.Any(p => p.SelfUserId == ownerUserId && p.TargetUserId == viewerUserId) ?? false;
        var isMeTargetContact = contacts?.Any(p => p.SelfUserId == viewerUserId && p.TargetUserId == ownerUserId) ?? false;

        return await EvaluatePhoneVisibilityAsync(ownerUserId, viewerUserId, isTargetMyContact, isMeTargetContact);
    }

    private async Task<PeerSettingsResult> BuildChannelPeerSettingsAsync(long ownerUserId, long channelId)
    {
        var channel = await channelAppService.GetAsync(channelId);
        if (channel == null || channel.IsDeleted || channel.IsMonoforum)
        {
            return EmptyResult();
        }

        var peer = new Peer(PeerType.Channel, channelId);
        var state = await stateStore.GetAsync(ownerUserId, peer);
        var legacy = await legacyPeerSettingsAppService.GetPeerSettingsAsync(ownerUserId, channelId);
        var barHidden = state?.BarHidden == true || legacy?.HiddenPeerSettingsBar == true;

        var member = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, ownerUserId));
        var isCreator = channel.CreatorId == ownerUserId;
        var adminEntry = channel.AdminList.FirstOrDefault(p => p.UserId == ownerUserId);
        var isAdmin = isCreator || adminEntry != null || member?.IsAdmin == true;
        var canInvite = isCreator || (adminEntry?.AdminRights.InviteUsers == true);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var settings = new TPeerSettings();

        // 1. Report irrelevant geolocation (location-based supergroup, non-admin member).
        if (!channel.Broadcast && channel.GeoPoint != null)
        {
            if (!isAdmin && !barHidden && state?.GeoReported != true)
            {
                settings.ReportGeo = true;
            }

            return new PeerSettingsResult(settings, [], []);
        }

        // 2. Invite new members (recently created small non-broadcast group, creator/inviter admin).
        if (!channel.Broadcast &&
            canInvite &&
            !barHidden &&
            now - channel.Date <= InviteMembersMaxAgeSeconds &&
            (channel.ParticipantsCount ?? 1) <= InviteMembersMaxParticipants)
        {
            settings.InviteMembers = true;
            return new PeerSettingsResult(settings, [], []);
        }

        // 3. Report spam (invited by a non-contact admin, non-admin member, no outgoing messages yet).
        if (!isAdmin &&
            !barHidden &&
            state?.SpamReported != true &&
            state?.Unarchived != true &&
            member is { Left: false, Kicked: false, ChatJoinType: ChatJoinType.InvitedByAdmin } &&
            member.InviterId != ownerUserId)
        {
            var inviterIsMyContact = false;
            if (member.InviterId > 0 && member.InviterId != MyTelegramConsts.GroupAnonymousBotUserId)
            {
                var contacts = await queryProcessor.ProcessAsync(
                    new GetContactListBySelfIdAndTargetUserIdQuery(ownerUserId, member.InviterId));
                inviterIsMyContact = contacts?.Any(p => p.SelfUserId == ownerUserId && p.TargetUserId == member.InviterId) ?? false;
            }

            if (!inviterIsMyContact && !await HasSentMessageInChannelAsync(channelId, ownerUserId))
            {
                settings.ReportSpam = true;
                var dialog = await queryProcessor.ProcessAsync(
                    new GetDialogByIdQuery(DialogId.Create(ownerUserId, PeerType.Channel, channelId).Value));
                settings.Autoarchived = state?.Autoarchived == true && dialog?.FolderId == 1;
            }
        }

        return new PeerSettingsResult(settings, [], []);
    }

    private async Task<PeerSettingsResult> BuildUserPeerSettingsAsync(
        long ownerUserId,
        long accessHashKeyId,
        long targetUserId,
        int layer)
    {
        var targetUser = await userAppService.GetAsync(targetUserId);
        if (targetUser == null)
        {
            return EmptyResult();
        }

        var selfUser = await userAppService.GetAsync(ownerUserId);
        var isSystem = PeerKindHelper.IsSystemUserId(targetUserId) || targetUser.Support;
        if (isSystem)
        {
            return EmptyResult();
        }

        var isBot = targetUser.Bot;
        var isDeleted = targetUser.IsDeleted == true;
        var peer = new Peer(PeerType.User, targetUserId);

        var contactReadModels = await queryProcessor.ProcessAsync(
            new GetContactListBySelfIdAndTargetUserIdQuery(ownerUserId, targetUserId));
        var myContact = contactReadModels?.FirstOrDefault(p => p.SelfUserId == ownerUserId && p.TargetUserId == targetUserId);
        var targetContact = contactReadModels?.FirstOrDefault(p => p.SelfUserId == targetUserId && p.TargetUserId == ownerUserId);
        var isMyContact = myContact != null;

        var isBlocked = await blockCacheAppService.IsBlockedAsync(ownerUserId, targetUserId);
        var state = await stateStore.GetAsync(ownerUserId, peer);
        var legacy = await legacyPeerSettingsAppService.GetPeerSettingsAsync(ownerUserId, targetUserId);
        var barHidden = state?.BarHidden == true || legacy?.HiddenPeerSettingsBar == true;

        var dialog = await queryProcessor.ProcessAsync(
            new GetDialogByIdQuery(DialogId.Create(ownerUserId, PeerType.User, targetUserId).Value));

        var hasOutgoing = await HasPrivateMessageAsync(ownerUserId, targetUserId, isOut: true);
        var hasIncoming = await HasPrivateMessageAsync(ownerUserId, targetUserId, isOut: false);

        var settings = new TPeerSettings();
        var users = new List<IUser>();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // === Plane 1: Mutually exclusive main action bar ===
        if (!isBlocked)
        {
            if (isBot || isDeleted)
            {
                // Bots and deleted accounts can never show add_contact, block_contact, share_contact,
                // request_chat_*, or account info — only report_spam (+ autoarchived) when they wrote
                // first and we have neither replied nor dismissed/reported.
                if (!barHidden &&
                    state?.SpamReported != true &&
                    state?.Unarchived != true &&
                    hasIncoming &&
                    !hasOutgoing)
                {
                    settings.ReportSpam = true;
                    settings.Autoarchived = state?.Autoarchived == true && dialog?.FolderId == 1;
                }
            }
            else
            {
                var mainBarSet = false;

                // Priority 1: Admin from a recent join request.
                if (!isMyContact && !barHidden && !hasOutgoing)
                {
                    var joinRequestMatch = await FindMatchingJoinRequestAsync(ownerUserId, targetUserId, now);
                    if (joinRequestMatch.HasValue)
                    {
                        settings.RequestChatTitle = joinRequestMatch.Value.Title;
                        settings.RequestChatDate = joinRequestMatch.Value.Date;
                        settings.RequestChatBroadcast = joinRequestMatch.Value.Broadcast;
                        mainBarSet = true;
                    }
                }

                // Priority 2: Report spam + Add contact + Block contact (+ Account Info, autoarchived, geo_distance).
                if (!mainBarSet &&
                    !isMyContact &&
                    !barHidden &&
                    state?.SpamReported != true &&
                    state?.Unarchived != true &&
                    hasIncoming &&
                    !hasOutgoing)
                {
                    settings.ReportSpam = true;
                    settings.AddContact = true;
                    settings.BlockContact = true;
                    settings.Autoarchived = state?.Autoarchived == true && dialog?.FolderId == 1;

                    if (state?.GeoDistance is >= 0)
                    {
                        settings.GeoDistance = state.GeoDistance.Value;
                    }

                    // Account info fields are ONLY attached when block_contact is active
                    // (TDLib DialogActionBar::fix drops them with an error otherwise).
                    if (targetUser.CreationTime is { Year: >= 2000 } created)
                    {
                        settings.RegistrationMonth = created.ToString("MM.yyyy", CultureInfo.InvariantCulture);
                    }

                    settings.PhoneCountry = PhoneCountryResolver.ResolveIso2(targetUser.PhoneNumber);

                    if (targetUser.NameChangeDate is > 0)
                    {
                        settings.NameChangeDate = targetUser.NameChangeDate.Value;
                    }

                    if (targetUser.ProfilePhotoUpdateDate is > 0)
                    {
                        settings.PhotoChangeDate = targetUser.ProfilePhotoUpdateDate.Value;
                    }

                    mainBarSet = true;
                }

                // Priority 3: Share phone number (target added us without phone, our phone is still
                // hidden from target, and no higher-priority anti-spam / join-request bar is active).
                // Must be evaluated before plain add_contact so non-contact recipients with default
                // "My Contacts" phone privacy still see the "Share my phone number" bar (while
                // keeping share_contact strictly mutually exclusive with add_contact).
                if (!mainBarSet &&
                    !string.IsNullOrEmpty(selfUser?.PhoneNumber) &&
                    targetContact != null &&
                    string.IsNullOrEmpty(targetContact.Phone) &&
                    (state?.ShareContactPending == true || (!barHidden && state?.ShareContactDismissed != true)))
                {
                    var phoneAlreadyVisible = await EvaluatePhoneVisibilityAsync(
                        ownerUserId,
                        targetUserId,
                        isTargetMyContact: isMyContact,
                        isMeTargetContact: true);
                    if (!phoneAlreadyVisible)
                    {
                        settings.ShareContact = true;
                        mainBarSet = true;
                    }
                }

                // Priority 4: Add contact only (e.g., we replied, unarchived, or opened chat first).
                if (!mainBarSet && !isMyContact && !barHidden && state?.SpamReported != true)
                {
                    settings.AddContact = true;
                    mainBarSet = true;
                }
            }
        }

        // === Plane 2: Phone privacy exception (need_contacts_exception) ===
        // Independent of barHidden: even after dismissing the action bar, adding the user from their
        // profile still needs to know whether a phone-privacy exception checkbox must be shown.
        if (!isBot &&
            !isDeleted &&
            !isMyContact &&
            !string.IsNullOrEmpty(selfUser?.PhoneNumber))
        {
            var visibleAfterAdding = await EvaluatePhoneVisibilityAsync(
                ownerUserId,
                targetUserId,
                isTargetMyContact: true,
                isMeTargetContact: targetContact != null);
            settings.NeedContactsException = !visibleAfterAdding;
        }

        // === Plane 3: Paid messages charged BY US to this peer (charge_paid_message_stars) ===
        if (!isBot && !isDeleted)
        {
            var chargeStars = await paidMessagesPolicy.GetRequiredStarsToSendAsync(
                senderUserId: targetUserId,
                recipientUserId: ownerUserId);
            if (chargeStars is > 0)
            {
                settings.ChargePaidMessageStars = chargeStars.Value;
            }
        }

        // === Plane 4: Connected business bot management bar ===
        if (!isBot && !isDeleted)
        {
            await businessBotNotifier.FillPeerSettingsAsync(settings, ownerUserId, targetUserId);
            if (settings.BusinessBotId is { } botId)
            {
                var reqCtx = new SimpleRequestContext(ownerUserId, accessHashKeyId, layer);
                try
                {
                    var botUser = await userConverterService.GetUserAsync(reqCtx, botId, layer: layer);
                    users.Add(botUser);
                }
                catch
                {
                    // If the bot account was deleted, clear the business bot bar so clients never
                    // receive a dangling business_bot_id without its User object.
                    settings.BusinessBotId = null;
                    settings.BusinessBotManageUrl = null;
                    settings.BusinessBotPaused = false;
                    settings.BusinessBotCanReply = false;
                }
            }
        }

        return new PeerSettingsResult(settings, users, []);
    }

    private async Task<(string Title, int Date, bool Broadcast)?> FindMatchingJoinRequestAsync(
        long requesterUserId,
        long adminUserId,
        int now)
    {
        var minDate = now - RequestChatMaxAgeSeconds;
        var joinRequests = await queryProcessor.ProcessAsync(
            new GetJoinRequestsByUserIdQuery(requesterUserId, minDate, RecentJoinRequestLimit));
        if (joinRequests == null || joinRequests.Count == 0)
        {
            return null;
        }

        foreach (var joinRequest in joinRequests)
        {
            if (joinRequest.Date <= 0)
            {
                continue;
            }

            var channel = await channelAppService.GetAsync(joinRequest.ChannelId);
            if (channel == null || channel.IsDeleted || string.IsNullOrEmpty(channel.Title))
            {
                continue;
            }

            var isChannelAdmin = channel.CreatorId == adminUserId ||
                                 channel.AdminList.Any(a => a.UserId == adminUserId);
            if (!isChannelAdmin)
            {
                continue;
            }

            return (channel.Title, joinRequest.Date, channel.Broadcast);
        }

        return null;
    }

    private async Task<bool> EvaluatePhoneVisibilityAsync(
        long ownerUserId,
        long viewerUserId,
        bool isTargetMyContact,
        bool isMeTargetContact)
    {
        var privacyList = await privacyAppService.GetPrivacyListAsync(ownerUserId);
        var phonePrivacy = privacyList?.FirstOrDefault(p => p.PrivacyType == PrivacyType.PhoneNumber);

        // From viewer's perspective when evaluating owner's privacy rules:
        // ContactOfTargetUser means viewer IS in owner's contacts (isTargetMyContact == true).
        var viewerContactType = (isMeTargetContact, isTargetMyContact) switch
        {
            (true, true) => ContactType.Mutual,
            (false, true) => ContactType.ContactOfTargetUser,
            (true, false) => ContactType.TargetUserIsMyContact,
            _ => ContactType.None
        };

        if (phonePrivacy == null || phonePrivacy.PrivacyValueDataList.Count == 0)
        {
            // Default rule for privacyKeyPhoneNumber is AllowContacts (UserConverterService.cs:572).
            return viewerContactType is ContactType.Mutual or ContactType.ContactOfTargetUser;
        }

        return privacyHelper.IsAllowedByPrivacy(viewerUserId, phonePrivacy, viewerContactType);
    }

    private async Task<bool> HasPrivateMessageAsync(long ownerUserId, long peerUserId, bool isOut)
    {
        var msgCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerUserId),
            Builders<BsonDocument>.Filter.Eq("ToPeerId", peerUserId),
            Builders<BsonDocument>.Filter.Eq("ToPeerType", (int)PeerType.User),
            Builders<BsonDocument>.Filter.Eq("Out", isOut));

        return await msgCol.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .Limit(1)
            .AnyAsync();
    }

    private async Task<bool> HasSentMessageInChannelAsync(long channelId, long senderUserId)
    {
        var msgCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("OwnerPeerId", channelId),
            Builders<BsonDocument>.Filter.Eq("ToPeerId", channelId),
            Builders<BsonDocument>.Filter.Eq("ToPeerType", (int)PeerType.Channel),
            Builders<BsonDocument>.Filter.Eq("SenderPeerId", senderUserId));

        return await msgCol.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .Limit(1)
            .AnyAsync();
    }

    private static PeerSettingsResult EmptyResult() => new(new TPeerSettings(), [], []);

    private sealed class SimpleRequestContext(long userId, long accessHashKeyId, int layer) : IRequestWithAccessHashKeyId
    {
        public long UserId { get; } = userId;
        public long AccessHashKeyId { get; } = accessHashKeyId;
        public int Layer { get; set; } = layer;
    }
}
