using MyTelegram.Messenger.Services.Contacts;

namespace MyTelegram.Messenger.Services.Impl;

public interface IContactHelper
{
    ContactType GetContactType(IContactReadModel? myContactReadModel,
        IContactReadModel? targetUserContactReadModel);

    ContactType GetContactType(long selfUserId, long targetUserId,
        IReadOnlyCollection<IContactReadModel> contactReadModels);
}

public class ContactHelper : IContactHelper, ITransientDependency
{
    public ContactType GetContactType(IContactReadModel? myContactReadModel,
        IContactReadModel? targetUserContactReadModel)
    {
        var contactType = (myContactReadModel, targetUserContactReadModel)
            switch
        {
            { myContactReadModel: not null, targetUserContactReadModel: not null } => ContactType.Mutual,
            { myContactReadModel: null, targetUserContactReadModel: not null } => ContactType
                .ContactOfTargetUser,
            { myContactReadModel: not null, targetUserContactReadModel: null } => ContactType
                .TargetUserIsMyContact,
            _ => ContactType.None
        };

        return contactType;
    }

    public ContactType GetContactType(long selfUserId, long targetUserId,
        IReadOnlyCollection<IContactReadModel> contactReadModels)
    {
        var myContactReadModel =
            contactReadModels.FirstOrDefault(p => p.SelfUserId == selfUserId && p.TargetUserId == targetUserId);
        var targetUserContactReadModel =
            contactReadModels.FirstOrDefault(p => p.SelfUserId == targetUserId && p.TargetUserId == selfUserId);

        var contactType = (myContactReadModel, targetUserContactReadModel)
            switch
        {
            { myContactReadModel: not null, targetUserContactReadModel: not null } => ContactType.Mutual,
            { myContactReadModel: null, targetUserContactReadModel: not null } => ContactType
                .ContactOfTargetUser,
            { myContactReadModel: not null, targetUserContactReadModel: null } => ContactType
                .TargetUserIsMyContact,
            _ => ContactType.None
        };

        return contactType;
    }
}

public class ContactAppService(
    IQueryProcessor queryProcessor,
    IPhotoAppService photoAppService,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IPeerHelper peerHelper,
    IPrivacyAppService privacyAppService,
    ILogger<ContactAppService> logger,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    : BaseAppService, IContactAppService, ITransientDependency
{
    private const int MinSearchKeywordLength = 2;
    private const int MinNonContactSearchKeywordLength = 3;
    private const int MaxSearchResultLimit = 50;
    private const int MinPhoneSearchDigits = 7;
    private const int MaxPhoneSearchDigits = 15;

    public ContactType GetContactType(long selfUserId, long targetUserId,
        IReadOnlyCollection<IContactReadModel> contactReadModels)
    {
        var myContactReadModel =
            contactReadModels.FirstOrDefault(p => p.SelfUserId == selfUserId && p.TargetUserId == targetUserId);
        var targetUserContactReadModel =
            contactReadModels.FirstOrDefault(p => p.SelfUserId == targetUserId && p.TargetUserId == selfUserId);

        return (myContactReadModel, targetUserContactReadModel) switch
        {
            { myContactReadModel: not null, targetUserContactReadModel: not null } => ContactType.Mutual,
            { myContactReadModel: null, targetUserContactReadModel: not null } => ContactType.ContactOfTargetUser,
            { myContactReadModel: not null, targetUserContactReadModel: null } => ContactType.TargetUserIsMyContact,
            _ => ContactType.None
        };
    }

    public async Task<ContactType> GetContactTypeAsync(long selfUserId, long targetUserId)
    {
        var contactReadModels =
            await queryProcessor.ProcessAsync(new GetContactListBySelfIdAndTargetUserIdQuery(selfUserId, targetUserId));

        return GetContactType(selfUserId, targetUserId, contactReadModels);
    }

    /// <summary>
    /// Drops matches on a Fragment collectible its holder has not activated: it is visible to the owner
    /// only. See https://corefork.telegram.org/api/fragment
    /// </summary>
    private async Task<List<IUserNameReadModel>> ExcludeDisabledCollectiblesAsync(long selfUserId,
        IReadOnlyCollection<IUserNameReadModel> matches)
    {
        if (matches.Count == 0)
        {
            return [];
        }

        var users = (await userAppService.GetListAsync(matches
                .Where(p => p.PeerType == PeerType.User && p.PeerId != selfUserId)
                .Select(p => p.PeerId).Distinct()))
            .ToDictionary(p => p.UserId);
        var channels = (await channelAppService.GetListAsync(matches
                .Where(p => p.PeerType == PeerType.Channel)
                .Select(p => p.PeerId).Distinct()))
            .ToDictionary(p => p.ChannelId);

        return matches.Where(p => p.PeerType switch
        {
            PeerType.User => !users.TryGetValue(p.PeerId, out var user) ||
                             !user.Usernames.IsDisabledCollectible(p.UserName),
            PeerType.Channel => !channels.TryGetValue(p.PeerId, out var channel) ||
                                channel.CreatorId == selfUserId ||
                                !channel.Usernames.IsDisabledCollectible(p.UserName),
            _ => true
        }).ToList();
    }

    public Task<SearchContactOutput> SearchAsync(long selfUserId, string keyword, int limit)
    {
        return SearchAsync(selfUserId, keyword, limit, onlyBroadcasts: false, onlyBots: false);
    }

    public async Task<SearchContactOutput> SearchAsync(
        long selfUserId,
        string keyword,
        int limit,
        bool onlyBroadcasts,
        bool onlyBots)
    {
        var searchKeyword = NormalizeSearchKeyword(keyword);
        if (searchKeyword.Length < MinSearchKeywordLength)
        {
            return EmptyOutput(selfUserId);
        }

        var defaultLimit = NormalizeLimit(limit);

        var matchedContacts = onlyBroadcasts
            ? []
            : await queryProcessor.ProcessAsync(new SearchContactQuery(selfUserId, searchKeyword, defaultLimit));

        var myContactIds = (await queryProcessor.ProcessAsync(new GetContactUserIdListQuery(selfUserId)))?
            .ToHashSet() ?? [];
        foreach (var contact in matchedContacts)
        {
            myContactIds.Add(contact.TargetUserId);
        }

        var userNameReadModels = await ExcludeDisabledCollectiblesAsync(
            selfUserId,
            await queryProcessor.ProcessAsync(new SearchUserNameQuery(searchKeyword)));

        var myUserIds = new List<long>();
        var myUserIdSet = new HashSet<long>();
        var globalUserIds = new List<long>();
        var globalUserIdSet = new HashSet<long>();

        void AddUserCandidate(long userId)
        {
            if (userId <= 0 || userId == selfUserId)
            {
                return;
            }

            if (myContactIds.Contains(userId))
            {
                if (myUserIdSet.Add(userId))
                {
                    myUserIds.Add(userId);
                }
            }
            else if (!myUserIdSet.Contains(userId) && globalUserIdSet.Add(userId))
            {
                globalUserIds.Add(userId);
            }
        }

        if (!onlyBroadcasts)
        {
            foreach (var c in matchedContacts)
            {
                AddUserCandidate(c.TargetUserId);
            }

            foreach (var u in userNameReadModels.Where(p => p.PeerType == PeerType.User))
            {
                AddUserCandidate(u.PeerId);
            }
        }

        var directMatchedUsers = new Dictionary<long, IUserReadModel>();
        if (!onlyBroadcasts &&
            options.CurrentValue.EnableSearchNonContacts &&
            searchKeyword.Length >= MinNonContactSearchKeywordLength)
        {
            var userReadModels2 = await queryProcessor.ProcessAsync(
                new SearchUserByKeywordQuery(searchKeyword, defaultLimit, OnlyPublicUsers: true));
            foreach (var u in userReadModels2)
            {
                if (u.IsDeleted == true)
                {
                    continue;
                }

                directMatchedUsers[u.UserId] = u;
                AddUserCandidate(u.UserId);
            }
        }

        // Non-contacts are only discoverable by their complete phone number, and only when their
        // privacyKeyAddedByPhone rule allows it (same as contacts.resolvePhone). Partial numbers must
        // never match, otherwise a prefix such as "7999" enumerates every account in that range.
        if (!onlyBroadcasts)
        {
            var phoneMatch = await FindUserByExactPhoneAsync(selfUserId, keyword);
            if (phoneMatch != null && phoneMatch.IsDeleted != true && !phoneMatch.Bot &&
                !PeerKindHelper.IsSystemUserId(phoneMatch.UserId))
            {
                directMatchedUsers[phoneMatch.UserId] = phoneMatch;
                AddUserCandidate(phoneMatch.UserId);
            }
        }

        var candidateUserIds = myUserIds.Concat(globalUserIds).Distinct().ToList();
        var usersById = new Dictionary<long, IUserReadModel>();
        if (candidateUserIds.Count > 0)
        {
            var loadedUsers = await userAppService.GetListAsync(candidateUserIds);
            foreach (var u in loadedUsers)
            {
                usersById[u.UserId] = u;
            }
        }

        foreach (var (uid, u) in directMatchedUsers)
        {
            usersById.TryAdd(uid, u);
        }

        bool IsEligibleUser(long userId)
        {
            if (!usersById.TryGetValue(userId, out var u) || u.IsDeleted == true)
            {
                return false;
            }

            if (onlyBots && !u.Bot)
            {
                return false;
            }

            return true;
        }

        var finalMyUserIds = myUserIds.Where(IsEligibleUser).Take(defaultLimit).ToList();
        var finalMyUserIdSet = finalMyUserIds.ToHashSet();
        var finalGlobalUserIds = globalUserIds
            .Where(id => !finalMyUserIdSet.Contains(id) && IsEligibleUser(id))
            .Take(defaultLimit)
            .ToList();

        var allUserReadModels = finalMyUserIds
            .Concat(finalGlobalUserIds)
            .Distinct()
            .Select(id => usersById[id])
            .ToList();

        var myChannelReadModels = new List<IChannelReadModel>();
        var globalChannelReadModels = new List<IChannelReadModel>();
        IReadOnlyCollection<IChannelMemberReadModel> channelMemberList = [];

        if (!onlyBots)
        {
            var channelIdList = userNameReadModels
                .Where(p => p.PeerType == PeerType.Channel)
                .Select(p => p.PeerId)
                .ToList();
            var channelIds2 = await queryProcessor.ProcessAsync(
                new GetChannelIdsByKeywordQuery(selfUserId, searchKeyword, defaultLimit));
            channelIdList.AddRange(channelIds2);
            channelIdList = channelIdList.Distinct().ToList();

            if (channelIdList.Count > 0)
            {
                var joinedChannelIds = (await queryProcessor.ProcessAsync(
                    new GetAllJoinedChannelIdListQuery(selfUserId)))?.ToHashSet() ?? [];

                var loadedChannels = await channelAppService.GetListAsync(channelIdList);
                var eligibleChannels = loadedChannels
                    .Where(c => !c.IsDeleted && !c.IsMonoforum && (!onlyBroadcasts || c.Broadcast))
                    .DistinctBy(c => c.ChannelId)
                    .ToList();

                foreach (var channel in eligibleChannels)
                {
                    if (joinedChannelIds.Contains(channel.ChannelId) || channel.CreatorId == selfUserId)
                    {
                        if (myChannelReadModels.Count < defaultLimit)
                        {
                            myChannelReadModels.Add(channel);
                        }
                    }
                    else if (HasActivePublicUsername(channel))
                    {
                        if (globalChannelReadModels.Count < defaultLimit)
                        {
                            globalChannelReadModels.Add(channel);
                        }
                    }
                }

                if (myChannelReadModels.Count > 0)
                {
                    var myChannelIds = myChannelReadModels.Select(c => c.ChannelId).ToList();
                    channelMemberList = await queryProcessor.ProcessAsync(
                        new GetChannelMemberListByChannelIdListQuery(selfUserId, myChannelIds)) ?? [];
                }
            }
        }

        // Load bidirectional contacts for all returned users so MutualContact and AllowContacts privacy work.
        var allUserIds = allUserReadModels.Select(p => p.UserId).ToList();
        IReadOnlyCollection<IContactReadModel> contactReadModels = matchedContacts;
        if (allUserIds.Count > 0)
        {
            var bidirectionalContacts = await queryProcessor.ProcessAsync(
                new GetContactListQuery(selfUserId, allUserIds));
            if (bidirectionalContacts != null && bidirectionalContacts.Count > 0)
            {
                contactReadModels = bidirectionalContacts;
            }
        }

        var allChannelsForPhotos = myChannelReadModels.Concat(globalChannelReadModels).ToList();
        var photoReadModels = await photoAppService.GetPhotosAsync(
            allUserReadModels,
            contactReadModels,
            allChannelsForPhotos);
        var privacyReadModels = allUserIds.Count == 0
            ? []
            : await privacyAppService.GetPrivacyListAsync(allUserIds);

        return new SearchContactOutput(
            selfUserId,
            allUserReadModels,
            photoReadModels,
            contactReadModels,
            myChannelReadModels,
            globalChannelReadModels,
            privacyReadModels,
            channelMemberList,
            finalMyUserIds,
            finalGlobalUserIds);
    }

    private static bool HasActivePublicUsername(IChannelReadModel channel)
    {
        if (!string.IsNullOrEmpty(channel.UserName))
        {
            return true;
        }

        return channel.Usernames?.Any(u => u.Active && !string.IsNullOrEmpty(u.Username)) ?? false;
    }

    private async Task<IUserReadModel?> FindUserByExactPhoneAsync(long selfUserId, string? keyword)
    {
        var raw = keyword?.Trim() ?? string.Empty;
        if (raw.Length == 0 || raw.Any(c => !char.IsAsciiDigit(c) && c is not ('+' or ' ' or '-' or '(' or ')')) ||
            raw.IndexOf('+', 1) >= 0)
        {
            return null;
        }

        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length is < MinPhoneSearchDigits or > MaxPhoneSearchDigits)
        {
            return null;
        }

        var user = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(digits));
        if (user == null || user.UserId == selfUserId)
        {
            return user;
        }

        var allowed = true;
        await privacyAppService.ApplyPrivacyAsync(selfUserId, user.UserId, _ => allowed = false,
            [PrivacyType.AddedByPhone]);
        return allowed ? user : null;
    }

    private static SearchContactOutput EmptyOutput(long selfUserId) => new(
        selfUserId,
        [],
        [],
        [],
        [],
        [],
        [],
        [],
        [],
        []);

    private static int NormalizeLimit(int limit)
    {
        return limit <= 0 ? 20 : Math.Min(limit, MaxSearchResultLimit);
    }

    private static string NormalizeSearchKeyword(string? keyword)
    {
        var q = keyword?.Trim() ?? string.Empty;
        return q.StartsWith('@') ? q[1..].Trim() : q;
    }
}
