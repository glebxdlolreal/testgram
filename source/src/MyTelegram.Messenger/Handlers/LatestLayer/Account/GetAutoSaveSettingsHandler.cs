using MyTelegram.Messenger.Services.AccountSettings;
using TAutoSaveSettings = MyTelegram.Schema.Account.TAutoSaveSettings;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get autosave settings
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getAutoSaveSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetAutoSaveSettingsHandler(
    IUserMediaSettingsStore mediaSettingsStore,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetAutoSaveSettings, MyTelegram.Schema.Account.IAutoSaveSettings>
{
    protected override async Task<MyTelegram.Schema.Account.IAutoSaveSettings> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetAutoSaveSettings obj)
    {
        var doc = await mediaSettingsStore.GetAutoSaveSettingsAsync(input.UserId);

        var exceptions = new TVector<IAutoSaveException>();
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();

        foreach (var ex in doc.Exceptions)
        {
            var peer = new Peer(ex.PeerType, ex.PeerId);
            var tlPeer = peer.ToPeer();
            if (tlPeer == null)
            {
                continue;
            }

            exceptions.Add(new TAutoSaveException
            {
                Peer = tlPeer,
                Settings = ex.Settings.ToTl()
            });

            if (ex.PeerType is PeerType.User or PeerType.Self)
            {
                userIds.Add(ex.PeerId);
            }
            else if (ex.PeerType == PeerType.Channel)
            {
                channelIds.Add(ex.PeerId);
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
        if (channelIds.Count > 0)
        {
            var channelModels = await channelAppService.GetListAsync(channelIds.ToList());
            var photos = await photoAppService.GetPhotosAsync(channelModels);
            var tlChats = chatConverterService.ToChannelList(input, channelModels, photos, null, layer: input.Layer);
            foreach (var c in tlChats) chats.Add(c);
        }

        return new TAutoSaveSettings
        {
            UsersSettings = doc.UsersSettings.ToTl(),
            ChatsSettings = doc.ChatsSettings.ToTl(),
            BroadcastsSettings = doc.BroadcastsSettings.ToTl(),
            Exceptions = exceptions,
            Users = users,
            Chats = chats
        };
    }
}
