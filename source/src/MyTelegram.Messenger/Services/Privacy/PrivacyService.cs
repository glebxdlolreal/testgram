using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Privacy;

public interface IPrivacyService
{
    Task<List<IPrivacyRule>> GetPrivacyRulesAsync(long userId, PrivacyType type);
    Task SetPrivacyRulesAsync(long userId, PrivacyType type, List<PrivacyRuleEntry> rules);
    Task<List<IPrivacyRule>> AddUserAllowExceptionAsync(long userId, PrivacyType type, long allowedUserId);
}

public class PrivacyService(IMongoDatabase mongoDatabase) : IPrivacyService, ISingletonDependency
{
    private const string CollectionName = "privacy-readmodel";
    private IMongoCollection<PrivacyDocument> Collection => mongoDatabase.GetCollection<PrivacyDocument>(CollectionName);

    public async Task<List<IPrivacyRule>> GetPrivacyRulesAsync(long userId, PrivacyType type)
    {
        var doc = await Collection.Find(p => p.UserId == userId && p.PrivacyType == type).FirstOrDefaultAsync();
        if (doc == null) return [GetDefaultRule(type)];
        var rules = doc.Rules.Where(p => p.IsSupportedByEvaluator).Select(PrivacyMapper.ToTlRule).ToList();
        return rules.Count == 0 ? [GetDefaultRule(type)] : rules;
    }

    /// <summary>
    /// Rule reported when the user never configured this key. Returning an empty rule list
    /// instead leaves clients guessing, and for the phone number the documented default is
    /// stricter than "everybody".
    /// See https://corefork.telegram.org/api/privacy
    /// </summary>
    public static IPrivacyRule GetDefaultRule(PrivacyType type) => type switch
    {
        PrivacyType.PhoneNumber => new TPrivacyValueAllowContacts(),
        // Documented default for inputPrivacyKeyBirthday is "only contacts".
        // See https://corefork.telegram.org/api/profile#birthday
        PrivacyType.Birthday => new TPrivacyValueAllowContacts(),
        // Paid-messages allowlist starts empty (nobody exempted until explicitly added).
        // See https://corefork.telegram.org/api/paid-messages
        PrivacyType.NoPaidMessages => new TPrivacyValueDisallowAll(),
        _ => new TPrivacyValueAllowAll()
    };

    public static PrivacyRuleEntry GetDefaultRuleEntry(PrivacyType type) => type switch
    {
        PrivacyType.PhoneNumber => new PrivacyRuleEntry { ValueType = PrivacyValueType.AllowContacts },
        PrivacyType.Birthday => new PrivacyRuleEntry { ValueType = PrivacyValueType.AllowContacts },
        PrivacyType.NoPaidMessages => new PrivacyRuleEntry { ValueType = PrivacyValueType.DisallowAll },
        _ => new PrivacyRuleEntry { ValueType = PrivacyValueType.AllowAll }
    };

    public async Task SetPrivacyRulesAsync(long userId, PrivacyType type, List<PrivacyRuleEntry> rules)
    {
        var doc = new PrivacyDocument
        {
            Id = $"{userId}:{(int)type}",
            UserId = userId,
            PrivacyType = type,
            Rules = rules.Where(p => p.IsSupportedByEvaluator).ToList()
        };
        await Collection.ReplaceOneAsync(
            p => p.UserId == userId && p.PrivacyType == type,
            doc,
            new ReplaceOptions { IsUpsert = true });
    }

    /// <summary>
    /// Adds <paramref name="allowedUserId"/> to the explicit <c>AllowUsers</c> rule for
    /// <paramref name="type"/> (and removes them from <c>DisallowUsers</c> if present), preserving
    /// all other rules (or the key's default rule if none were saved yet).
    /// Used by <c>contacts.addContact(add_phone_privacy_exception=true)</c> and
    /// <c>contacts.acceptContact</c>.
    /// </summary>
    public async Task<List<IPrivacyRule>> AddUserAllowExceptionAsync(long userId, PrivacyType type, long allowedUserId)
    {
        var doc = await Collection.Find(p => p.UserId == userId && p.PrivacyType == type).FirstOrDefaultAsync();
        var rules = doc?.Rules.Where(p => p.IsSupportedByEvaluator).ToList() ?? [];
        if (rules.Count == 0)
        {
            rules.Add(GetDefaultRuleEntry(type));
        }

        // Remove from any explicit DisallowUsers rule so AllowUsers takes effect cleanly.
        foreach (var rule in rules.Where(r => r.ValueType == PrivacyValueType.DisallowUsers).ToList())
        {
            rule.UserIds?.RemoveAll(id => id == allowedUserId);
            if (rule.UserIds == null || rule.UserIds.Count == 0)
            {
                rules.Remove(rule);
            }
        }

        var allowUsersRule = rules.FirstOrDefault(r => r.ValueType == PrivacyValueType.AllowUsers);
        if (allowUsersRule == null)
        {
            rules.Insert(0, new PrivacyRuleEntry
            {
                ValueType = PrivacyValueType.AllowUsers,
                UserIds = [allowedUserId]
            });
        }
        else
        {
            allowUsersRule.UserIds ??= [];
            if (!allowUsersRule.UserIds.Contains(allowedUserId))
            {
                allowUsersRule.UserIds.Add(allowedUserId);
            }
        }

        await SetPrivacyRulesAsync(userId, type, rules);
        return rules.Select(PrivacyMapper.ToTlRule).ToList();
    }
}
