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
    IUserAppService userAppService) : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetStatuses, TVector<MyTelegram.Schema.IContactStatus>>
{
    protected override async Task<TVector<IContactStatus>> HandleCoreAsync(IRequestInput input, RequestGetStatuses obj)
    {
        var contactReadModels = await queryProcessor.ProcessAsync(new GetContactsByUserIdQuery(input.UserId), default);
        var targetUserIds = contactReadModels.Select(p => p.TargetUserId).Distinct().ToList();

        // This method bypassed privacyKeyStatusTimestamp entirely: exact last seen timestamps
        // were returned for every contact, even those who hid them. Users who disallowed us
        // are coarsened, and non-Premium callers who hide their own last seen from a contact
        // see the contact's status coarsened with by_me=true (reciprocity rule).
        var restrictedByTarget = new HashSet<long>();
        var restrictedBySelf = new HashSet<long>();
        if (targetUserIds.Count > 0)
        {
            await privacyAppService.ApplyPrivacyListAsync(input.UserId, targetUserIds,
                (_, restrictedUserId) => restrictedByTarget.Add(restrictedUserId),
                [PrivacyType.StatusTimestamp]);

            var selfUser = await userAppService.GetAsync(input.UserId);
            if (selfUser?.Premium != true)
            {
                foreach (var targetId in targetUserIds)
                {
                    if (restrictedByTarget.Contains(targetId))
                    {
                        continue;
                    }

                    await privacyAppService.ApplyPrivacyAsync(targetId, input.UserId,
                        _ => restrictedBySelf.Add(targetId),
                        PrivacyType.StatusTimestamp);
                }
            }
        }

        var statusList = new List<IContactStatus>();
        foreach (var contactReadModel in contactReadModels)
        {
            var status = userStatusAppService.GetUserStatus(contactReadModel.TargetUserId);
            if (restrictedByTarget.Contains(contactReadModel.TargetUserId))
            {
                status = PrivacyMaskingHelper.MaskStatusTimestamp(status, byMe: false);
            }
            else if (restrictedBySelf.Contains(contactReadModel.TargetUserId))
            {
                status = PrivacyMaskingHelper.MaskStatusTimestamp(status, byMe: true);
            }

            statusList.Add(new TContactStatus { Status = status, UserId = contactReadModel.TargetUserId });
        }

        return [.. statusList];
    }
}