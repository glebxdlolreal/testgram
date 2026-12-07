using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Fetch all contacts with birthdays that fall within +1/-1 days, relative to the current day,
/// respecting <c>inputPrivacyKeyBirthday</c> (only contacts by default).
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.getBirthdays"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetBirthdaysHandler(
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IPrivacyAppService privacyAppService,
    IUserConverterService userConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetBirthdays, MyTelegram.Schema.Contacts.IContactBirthdays>
{
    protected override async Task<MyTelegram.Schema.Contacts.IContactBirthdays> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestGetBirthdays obj)
    {
        var contacts = await queryProcessor.ProcessAsync(new GetContactsByUserIdQuery(input.UserId));
        var targetUserIds = contacts
            .Select(c => c.TargetUserId)
            .Where(id => id > 0 && id != input.UserId)
            .Distinct()
            .ToList();

        if (targetUserIds.Count == 0)
        {
            return new TContactBirthdays
            {
                Contacts = [],
                Users = new TVector<IUser>()
            };
        }

        var nowUtc = DateTime.UtcNow;
        var userReadModels = await userAppService.GetListAsync(targetUserIds);
        var candidates = userReadModels
            .Where(u => u.IsDeleted != true &&
                        !u.Bot &&
                        u.Birthday != null &&
                        BirthdayHelper.IsWithinOneDay(u.Birthday.Day, u.Birthday.Month, nowUtc))
            .ToList();

        if (candidates.Count == 0)
        {
            return new TContactBirthdays
            {
                Contacts = [],
                Users = new TVector<IUser>()
            };
        }

        var candidateIds = candidates.Select(u => u.UserId).ToList();
        var hiddenIds = new HashSet<long>();
        await privacyAppService.ApplyPrivacyListAsync(
            input.UserId,
            candidateIds,
            (_, restrictedId) => hiddenIds.Add(restrictedId),
            [PrivacyType.Birthday]);

        var visible = candidates.Where(u => !hiddenIds.Contains(u.UserId)).ToList();
        if (visible.Count == 0)
        {
            return new TContactBirthdays
            {
                Contacts = [],
                Users = new TVector<IUser>()
            };
        }

        var visibleIds = visible.Select(u => u.UserId).ToList();
        var users = await userConverterService.GetUserListAsync(
            input,
            visibleIds,
            skipSetContactProperties: false,
            skipCheckPrivacy: false,
            layer: input.Layer);

        var contactBirthdays = new TVector<IContactBirthday>(visible.Select(u => new TContactBirthday
        {
            ContactId = u.UserId,
            Birthday = new TBirthday
            {
                Day = u.Birthday!.Day,
                Month = u.Birthday.Month,
                Year = u.Birthday.Year
            }
        }));

        return new TContactBirthdays
        {
            Contacts = contactBirthdays,
            Users = new TVector<IUser>(users)
        };
    }
}
