using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Privacy;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Use this method to obtain the online statuses of all contacts with an accessible Telegram account.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.getStatuses"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetStatusesHandler(
    IUserStatusCacheAppService userStatusAppService,
    IQueryProcessor queryProcessor,
    IPrivacyAppService privacyAppService,
    IPrivacyHelper privacyHelper,
    IContactHelper contactHelper,
    IUserAppService userAppService,
    IBlockCacheAppService blockCacheAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetStatuses, TVector<MyTelegram.Schema.IContactStatus>>
{
    protected override async Task<TVector<IContactStatus>> HandleCoreAsync(IRequestInput input, RequestGetStatuses obj)
    {
        var contactReadModels = await queryProcessor.ProcessAsync(new GetContactsByUserIdQuery(input.UserId), default);
        var rawTargetUserIds = contactReadModels
            .Select(p => p.TargetUserId)
            .Where(id => id > 0 && id != input.UserId)
            .Distinct()
            .ToList();

        if (rawTargetUserIds.Count == 0)
        {
            return [];
        }

        var userReadModels = await userAppService.GetListAsync(rawTargetUserIds);
        var targetUserIds = userReadModels
            .Where(u => u.IsDeleted != true && !u.Bot && !PeerKindHelper.IsSystemUserId(u.UserId))
            .Select(u => u.UserId)
            .Distinct()
            .ToList();

        if (targetUserIds.Count == 0)
        {
            return [];
        }

        var restrictedByTarget = new HashSet<long>();
        await privacyAppService.ApplyPrivacyListAsync(input.UserId, targetUserIds,
            (_, restrictedUserId) => restrictedByTarget.Add(restrictedUserId),
            [PrivacyType.StatusTimestamp]);

        // Reciprocity rule: non-Premium callers who hide their own last seen from a contact see
        // that contact's status coarsened with by_me=true. Evaluate in O(1) DB queries instead of N+1.
        var restrictedBySelf = new HashSet<long>();
        var selfUser = await userAppService.GetAsync(input.UserId);
        if (selfUser?.Premium != true)
        {
            var selfPrivacyList = await privacyAppService.GetPrivacyListAsync(input.UserId);
            var selfStatusPrivacy = selfPrivacyList.FirstOrDefault(p => p.PrivacyType == PrivacyType.StatusTimestamp);
            if (selfStatusPrivacy != null)
            {
                var bidirectionalContacts = await queryProcessor.ProcessAsync(
                    new GetContactListQuery(input.UserId, targetUserIds));
                var myContacts = bidirectionalContacts
                    .Where(p => p.SelfUserId == input.UserId)
                    .DistinctBy(p => p.TargetUserId)
                    .ToDictionary(p => p.TargetUserId);
                var targetContacts = bidirectionalContacts
                    .Where(p => p.TargetUserId == input.UserId)
                    .DistinctBy(p => p.SelfUserId)
                    .ToDictionary(p => p.SelfUserId);

                foreach (var targetId in targetUserIds)
                {
                    if (restrictedByTarget.Contains(targetId))
                    {
                        continue;
                    }

                    myContacts.TryGetValue(targetId, out var selfHasTarget);
                    targetContacts.TryGetValue(targetId, out var targetHasSelf);
                    var reverseContactType = contactHelper.GetContactType(targetHasSelf, selfHasTarget);
                    if (!privacyHelper.IsAllowedByPrivacy(targetId, selfStatusPrivacy, reverseContactType))
                    {
                        restrictedBySelf.Add(targetId);
                    }
                }
            }
        }

        var blockedByTargets = await blockCacheAppService.GetBlockedByUserIdsAsync(input.UserId, targetUserIds) ?? [];
        var statusList = new List<IContactStatus>(targetUserIds.Count);
        foreach (var targetUserId in targetUserIds)
        {
            IUserStatus status;
            if (blockedByTargets.Contains(targetUserId))
            {
                status = new TUserStatusEmpty();
            }
            else
            {
                status = userStatusAppService.GetUserStatus(targetUserId);
                if (restrictedByTarget.Contains(targetUserId))
                {
                    status = PrivacyMaskingHelper.MaskStatusTimestamp(status, byMe: false);
                }
                else if (restrictedBySelf.Contains(targetUserId))
                {
                    status = PrivacyMaskingHelper.MaskStatusTimestamp(status, byMe: true);
                }
            }

            statusList.Add(new TContactStatus { Status = status, UserId = targetUserId });
        }

        return [.. statusList];
    }
}
