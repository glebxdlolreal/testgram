using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Users;
/// <summary>
/// Check whether we can write to the specified users, used to implement bulk checks for <a href="https://corefork.telegram.org/api/privacy#require-premium-for-new-non-contact-users">Premium-only messages »</a> and <a href="https://corefork.telegram.org/api/paid-messages">paid messages »</a>.For each input user, returns a <a href="https://corefork.telegram.org/type/RequirementToContact">RequirementToContact</a> constructor (at the same offset in the vector) containing requirements to contact them.
/// <para><c>See <a href="https://corefork.telegram.org/method/users.getRequirementsToContact"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetRequirementsToContactHandler(
    IPeerHelper peerHelper,
    IUserAppService userAppService,
    IContactAppService contactAppService,
    IPaidMessagesPolicyService paidMessagesPolicyService)
    : RpcResultObjectHandler<MyTelegram.Schema.Users.RequestGetRequirementsToContact, TVector<MyTelegram.Schema.IRequirementToContact>>
{
    protected override async Task<TVector<MyTelegram.Schema.IRequirementToContact>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Users.RequestGetRequirementsToContact obj)
    {
        var result = new TVector<IRequirementToContact>();
        var selfUser = await userAppService.GetAsync(input.UserId);
        var selfIsPremium = selfUser?.Premium == true;

        foreach (var inputUser in obj.Id)
        {
            try
            {
                var targetPeer = peerHelper.GetPeer(inputUser, input.UserId);
                var targetUserId = targetPeer.PeerId;
                if (targetPeer.PeerType != PeerType.User || targetUserId <= 0 || targetUserId == input.UserId)
                {
                    result.Add(new TRequirementToContactEmpty());
                    continue;
                }

                var userReadModel = await userAppService.GetAsync(targetUserId);
                if (userReadModel == null || userReadModel.Bot || userReadModel.IsDeleted == true)
                {
                    result.Add(new TRequirementToContactEmpty());
                    continue;
                }

                // Exemption-aware paid messages check.
                var requiredStars = await paidMessagesPolicyService.GetRequiredStarsToSendAsync(input.UserId, targetUserId);
                if (requiredStars is > 0)
                {
                    result.Add(new TRequirementToContactPaidMessages
                    {
                        StarsAmount = requiredStars.Value
                    });
                    continue;
                }

                // Premium-only requirement for non-contacts when caller is not Premium.
                if (userReadModel.GlobalPrivacySettings?.NewNoncontactPeersRequirePremium == true && !selfIsPremium)
                {
                    var contactType = await contactAppService.GetContactTypeAsync(input.UserId, targetUserId);
                    if (contactType is not (ContactType.Mutual or ContactType.ContactOfTargetUser))
                    {
                        result.Add(new TRequirementToContactPremium());
                        continue;
                    }
                }

                result.Add(new TRequirementToContactEmpty());
            }
            catch
            {
                result.Add(new TRequirementToContactEmpty());
            }
        }

        return result;
    }
}
