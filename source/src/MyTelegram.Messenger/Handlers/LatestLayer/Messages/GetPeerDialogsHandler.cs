using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.SecretChat;
using MyTelegram.Schema.Updates;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get dialog info of specified peers
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 FROZEN_PARTICIPANT_MISSING The current account is <a href="https://corefork.telegram.org/api/auth#frozen-accounts">frozen</a>, and cannot access the specified peer.
/// 400 INPUT_PEERS_EMPTY The specified peer array is empty.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getPeerDialogs"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPeerDialogsHandler(
    IDialogAppService dialogAppService,
    IPeerHelper peerHelper,
    IPtsHelper ptsHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IDialogConverterService dialogConverterService,
    IChannelAppService channelAppService,
    IChatConverterService chatConverterService,
    ILayeredService<IPeerNotifySettingsConverter>? peerNotifySettingsLayeredService = null,
    ISecretChatMessageStore? secretChatMessageStore = null,
    IBotQtsCounter? botQtsCounter = null, Services.Communities.CommunityService? communities = null) : RpcResultObjectHandler<RequestGetPeerDialogs, IPeerDialogs>
{
    protected override async Task<IPeerDialogs> HandleCoreAsync(IRequestInput input, RequestGetPeerDialogs obj)
    {
        var userId = input.UserId;
        var peerList = new List<Peer>();
        var requested = obj.Peers.OfType<TInputDialogPeerCommunity>().Select(p => p.Community).ToList();
        var communityChats = new List<TCommunity>();
        if (requested.Count != 0)
        {
            if (communities == null || requested.Any(c => c is not TInputChannel))
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            var channels = requested.OfType<TInputChannel>().ToList();
            var rows = await communities!.FindAsync(input, channels);
            if (channels.Any(c => !rows.ContainsKey(c.ChannelId))) RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            communityChats = await communities.ChatsAsync(input, rows.Values);
            communityChats.RemoveAll(c => c.Left);
        }
        var communityDialogs = communityChats.Select(c => new TDialogCommunity
        {
            CommunityId = c.Id, NotifySettings = new TPeerNotifySettings()
        });
        foreach (var inputDialogPeer in obj.Peers)
        {
            switch (inputDialogPeer)
            {
                case TInputDialogPeer dialogPeer when dialogPeer.Peer is TInputPeerSelf || dialogPeer.Peer is TInputPeerEmpty:
                    continue;
                case TInputDialogPeer dialogPeer:
                    {
                        var peer = peerHelper.GetPeer(dialogPeer.Peer, userId);
                        if (peerHelper.IsEncryptedDialogPeer(peer.PeerId))
                        {
                            continue;
                        }

                        peerList.Add(peer);
                        break;
                    }

                case TInputDialogPeerFolder inputDialogPeerFolder:
                    {
                        var peers = await queryProcessor.ProcessAsync(new GetDialogsByFolderIdQuery(userId, inputDialogPeerFolder.FolderId));
                        peerList.AddRange(peers);
                    }

                    break;
            }
        }

        // Deleted channels must not produce synthetic dialogs; instead return channelForbidden in
        // chats so clients immediately purge stale locally-cached entries.
        var deletedChannelIds = new HashSet<long>();
        var deletedChannelChats = new List<IChat>();
        foreach (var channelPeerId in peerList
                     .Where(p => p.PeerType == PeerType.Channel)
                     .Select(p => p.PeerId)
                     .Distinct())
        {
            var channel = await channelAppService.GetAsync((long?)channelPeerId);
            if (channel is { IsDeleted: true })
            {
                deletedChannelIds.Add(channelPeerId);
                deletedChannelChats.Add(chatConverterService.ToChannel(input, channel, null, null, null));
            }
        }
        await chatConverterService.ApplyChannelDecorationsAsync(input, deletedChannelChats);

        var activePeerList = deletedChannelIds.Count == 0
            ? peerList
            : peerList.Where(p => p.PeerType != PeerType.Channel || !deletedChannelIds.Contains(p.PeerId)).ToList();

        if (activePeerList.Count == 0 && (deletedChannelChats.Count > 0 || requested.Count > 0))
        {
            return new TPeerDialogs
            {
                Dialogs = [.. communityDialogs],
                Messages = new TVector<IMessage>(),
                Chats = [.. deletedChannelChats, .. communityChats],
                Users = new TVector<IUser>(),
                State = await BuildCurrentStateAsync(input)
            };
        }

        var limit = activePeerList.Count == 0 ? 10 : activePeerList.Count;
        var output = await dialogAppService.GetDialogsAsync(new GetDialogInput { OwnerId = userId, Limit = limit, PeerIdList = activePeerList.Select(p => p.PeerId).ToList() });
        var pts = await queryProcessor.ProcessAsync(new GetPtsByPeerIdQuery(input.UserId));
        var cachedPts = ptsHelper.GetCachedPts(input.UserId);
        output.PtsReadModel = pts;
        output.CachedPts = cachedPts;
        var peerDialogs = dialogConverterService.ToPeerDialogs(input, output);
        await chatConverterService.ApplyChannelDecorationsAsync(input, peerDialogs.Chats);
        foreach (var dialog in peerDialogs.Dialogs)
        {
            switch (dialog)
            {
                case TDialog d:
                    var m = output.MessageList.FirstOrDefault(p => p.MessageId == d.TopMessage);
                    break;
                case TDialogFolder dialogFolder:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(dialog));
            }
        }

        if (peerDialogs.Dialogs.Count == 0 && activePeerList.Count > 0)
        {
            var userIds = activePeerList.Where(p => p.PeerType == PeerType.User).Select(p => p.PeerId).Distinct().ToList();
            var users = await userConverterService.GetUserListAsync(input, userIds, false, false);
            var channels = output.ChannelList.ToDictionary(k => k.ChannelId, v => v);
            var notifySettingsConverter = peerNotifySettingsLayeredService?.GetConverter(input.Layer);
            var dialogs = new TVector<IDialog>();
            foreach (var p in activePeerList.Where(p => p.PeerType != PeerType.Channel || channels.ContainsKey(p.PeerId)))
            {
                IPeerNotifySettings notifySettings = new TPeerNotifySettings();
                if (notifySettingsConverter != null)
                {
                    var notifyId = PeerNotifySettingsId.Create(userId, p.PeerType, p.PeerId);
                    var notifyReadModel = await queryProcessor.ProcessAsync(new GetPeerNotifySettingsByIdQuery(notifyId.Value));
                    notifySettings = notifySettingsConverter.ToPeerNotifySettings(notifyReadModel);
                }

                var d = new TDialog
                {
                    Peer = p.ToPeer(),
                    NotifySettings = notifySettings,
                };
                if (p.PeerType == PeerType.Channel)
                {
                    if (channels.TryGetValue(p.PeerId, out var channel))
                    {
                        d.TopMessage = channel.TopMessageId;
                        d.Pts = output.ChannelPtsByChannelId != null &&
                                output.ChannelPtsByChannelId.TryGetValue(p.PeerId, out var latestChannelPts)
                            ? Math.Max(channel.Pts, latestChannelPts)
                            : channel.Pts;
                    }
                }

                dialogs.Add(d);
            }

            peerDialogs.Dialogs = dialogs;
            if (peerDialogs.Users == null)
            {
                peerDialogs.Users = new TVector<IUser>();
            }

            foreach (var user in users)
            {
                peerDialogs.Users.Add(user);
            }
        }

        if (deletedChannelChats.Count > 0)
        {
            peerDialogs.Chats ??= new TVector<IChat>();
            var existingChatIds = peerDialogs.Chats.Select(c => c.Id).ToHashSet();
            foreach (var deletedChat in deletedChannelChats)
            {
                if (existingChatIds.Add(deletedChat.Id))
                {
                    peerDialogs.Chats.Add(deletedChat);
                }
            }
        }

        if (communities != null && input.Layer >= 228)
            await communities.DecorateAsync(input, peerDialogs.Chats, peerDialogs.Users);
        peerDialogs.Chats.AddRange(communityChats);
        peerDialogs.Dialogs.AddRange(communityDialogs);
        peerDialogs.State = await BuildCurrentStateAsync(input);
        return peerDialogs;
    }

    private async Task<TState> BuildCurrentStateAsync(IRequestInput input)
    {
        var ptsCacheItem = await ptsHelper.GetPtsForUserAsync(input.UserId);
        var qts = ptsCacheItem.Qts;
        if (secretChatMessageStore != null)
        {
            qts = Math.Max(qts, await secretChatMessageStore.GetHighestQtsAsync(input.UserId, input.PermAuthKeyId));
        }

        if (botQtsCounter != null)
        {
            qts = Math.Max(qts, await botQtsCounter.GetAsync(input.UserId));
        }

        return new TState
        {
            Pts = Math.Max(ptsCacheItem.Pts, MyTelegramConsts.PtsInitId),
            Qts = qts,
            Seq = Math.Max(ptsCacheItem.Seq, 1),
            UnreadCount = Math.Max(0, ptsCacheItem.UnreadCount),
            Date = CurrentDate
        };
    }
}
