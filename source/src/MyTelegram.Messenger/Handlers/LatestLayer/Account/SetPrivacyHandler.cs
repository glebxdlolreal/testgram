using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Change privacy settings of current account.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.setPrivacy"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetPrivacyHandler(
    IPrivacyService privacyService,
    IObjectMessageSender messageSender,
    IAccessHashHelper2 accessHashHelper,
    IPrivacyEntitiesHelper privacyEntitiesHelper)
    : RpcResultObjectHandler<RequestSetPrivacy, IPrivacyRules>
{
    protected override async Task<IPrivacyRules> HandleCoreAsync(IRequestInput input, RequestSetPrivacy obj)
    {
        var type = PrivacyMapper.ToPrivacyType(obj.Key);

        // Validate access hashes for every InputUser referenced in AllowUsers / DisallowUsers rules.
        foreach (var rule in obj.Rules)
        {
            IEnumerable<IInputUser>? inputUsers = rule switch
            {
                TInputPrivacyValueAllowUsers allow => allow.Users,
                TInputPrivacyValueDisallowUsers disallow => disallow.Users,
                _ => null
            };
            if (inputUsers == null)
            {
                continue;
            }

            foreach (var inputUser in inputUsers)
            {
                if (inputUser is TInputUserEmpty)
                {
                    RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                }

                await accessHashHelper.CheckAccessHashAsync(input, inputUser);
            }
        }

        var rules = obj.Rules.Select(PrivacyMapper.ToPrivacyRuleEntry).ToList();
        await privacyService.SetPrivacyRulesAsync(input.UserId, type, rules);
        var tlRules = await privacyService.GetPrivacyRulesAsync(input.UserId, type);
        var (users, chats) = await privacyEntitiesHelper.LoadEntitiesAsync(input, tlRules);

        var privacyKey = PrivacyMapper.ToPrivacyKey(type);
        var updatePrivacy = new TUpdatePrivacy
        {
            Key = privacyKey,
            Rules = new TVector<IPrivacyRule>(tlRules)
        };
        var updates = new TUpdates
        {
            Updates = [updatePrivacy],
            Users = users,
            Chats = chats,
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };

        // Exclude by PermAuthKeyId (not temp AuthKeyId) so PFS sessions work properly.
        await messageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);

        return new TPrivacyRules
        {
            Rules = new TVector<IPrivacyRule>(tlRules),
            Chats = chats,
            Users = users
        };
    }
}
