namespace MyTelegram.Messenger.Services.Privacy;

public interface IPrivacyEntitiesHelper
{
    Task<(TVector<IUser> Users, TVector<IChat> Chats)> LoadEntitiesAsync(
        IRequestInput input,
        IEnumerable<IPrivacyRule> rules);
}

public sealed class PrivacyEntitiesHelper(
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService) : IPrivacyEntitiesHelper, ITransientDependency
{
    public async Task<(TVector<IUser> Users, TVector<IChat> Chats)> LoadEntitiesAsync(
        IRequestInput input,
        IEnumerable<IPrivacyRule> rules)
    {
        var userIds = new HashSet<long>();
        var chatIds = new HashSet<long>();

        foreach (var rule in rules)
        {
            switch (rule)
            {
                case TPrivacyValueAllowUsers allowUsers:
                    foreach (var uid in allowUsers.Users) userIds.Add(uid);
                    break;
                case TPrivacyValueDisallowUsers disallowUsers:
                    foreach (var uid in disallowUsers.Users) userIds.Add(uid);
                    break;
                case TPrivacyValueAllowChatParticipants allowChats:
                    foreach (var cid in allowChats.Chats) chatIds.Add(cid);
                    break;
                case TPrivacyValueDisallowChatParticipants disallowChats:
                    foreach (var cid in disallowChats.Chats) chatIds.Add(cid);
                    break;
            }
        }

        var users = new TVector<IUser>();
        if (userIds.Count > 0)
        {
            var userModels = await userAppService.GetListAsync(userIds.ToList());
            var photos = await photoAppService.GetPhotosAsync(userModels);
            var tlUsers = await userConverterService.ToUserListAsync(input, userModels, photos, layer: input.Layer);
            foreach (var u in tlUsers) users.Add(u);
        }

        var chats = new TVector<IChat>();
        if (chatIds.Count > 0)
        {
            var channelModels = await channelAppService.GetListAsync(chatIds.ToList());
            var photos = await photoAppService.GetPhotosAsync(channelModels);
            var tlChats = chatConverterService.ToChannelList(input, channelModels, photos, null, layer: input.Layer);
            foreach (var c in tlChats) chats.Add(c);
        }

        return (users, chats);
    }
}
