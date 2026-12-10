using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.CommandServer.EventHandlers;

/// <summary>
/// Posts the <c>messageActionRequestedPeer</c>/<c>messageActionRequestedPeerSentMe</c> or
/// <c>messageActionManagedBotCreated</c> service message a user's peer selection leaves in the bot
/// chat, and lets @PremiumBot answer its own button requests.
/// </summary>
public class BotRequestedPeerEventHandler(
    IMessageAppService messageAppService,
    IPremiumBotService premiumBotService,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    ILayeredService<IPhotoConverter> photoLayeredService)
    : IEventHandler<BotRequestedPeerEvent>, ITransientDependency
{
    public async Task HandleEventAsync(BotRequestedPeerEvent eventData)
    {
        var input = new RequestInput(string.Empty, ConnectionType.UnKnown, Guid.NewGuid(), 0, 0, 0, eventData.UserId,
            eventData.PermAuthKeyId, eventData.PermAuthKeyId, eventData.Layer, DateTime.UtcNow.ToTimestamp(),
            DeviceType.Unknown, string.Empty, 0, 0);

        IMessageAction action;
        if (eventData.IsManagedBotCreated && eventData.Peers.Count > 0)
        {
            action = new TMessageActionManagedBotCreated
            {
                BotId = eventData.Peers[0].PeerId
            };
        }
        else if (eventData.NameRequested || eventData.UsernameRequested || eventData.PhotoRequested)
        {
            var requestedPeers = await BuildRequestedPeersAsync(eventData);
            action = new TMessageActionRequestedPeerSentMe
            {
                ButtonId = eventData.ButtonId,
                Peers = requestedPeers
            };
        }
        else
        {
            var peers = new TVector<IPeer>(eventData.Peers.Select(peer => (IPeer)(peer.PeerType switch
            {
                PeerType.Chat => new TPeerChat { ChatId = peer.PeerId },
                PeerType.Channel => new TPeerChannel { ChannelId = peer.PeerId },
                _ => new TPeerUser { UserId = peer.PeerId }
            })));
            action = new TMessageActionRequestedPeer
            {
                ButtonId = eventData.ButtonId,
                Peers = peers
            };
        }

        IInputReplyTo? replyTo = eventData.MsgId is > 0 and var msgId
            ? new TInputReplyToMessage { ReplyToMsgId = msgId }
            : null;

        await messageAppService.SendMessageAsync([new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            eventData.UserId,
            new Peer(PeerType.User, eventData.BotUserId),
            string.Empty,
            Random.Shared.NextInt64(),
            inputReplyTo: replyTo,
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action)]);

        if (eventData.BotUserId == PremiumBotService.BotUserId)
        {
            await premiumBotService.HandleRequestedPeerAsync(input, eventData.ButtonId, eventData.Peers);
        }
    }

    private async Task<TVector<IRequestedPeer>> BuildRequestedPeersAsync(BotRequestedPeerEvent eventData)
    {
        var result = new TVector<IRequestedPeer>();
        var photoConverter = photoLayeredService.GetConverter(Layers.LayerLatest);

        var userIds = eventData.Peers.Where(p => p.PeerType is PeerType.User or PeerType.Self)
            .Select(p => p.PeerId).Distinct().ToList();
        var channelIds = eventData.Peers.Where(p => p.PeerType == PeerType.Channel)
            .Select(p => p.PeerId).Distinct().ToList();

        var users = userIds.Count > 0
            ? (await userAppService.GetListAsync(userIds)).ToDictionary(u => u.UserId)
            : new Dictionary<long, IUserReadModel>();
        var channels = channelIds.Count > 0
            ? (await channelAppService.GetListAsync(channelIds)).ToDictionary(c => c.ChannelId)
            : new Dictionary<long, IChannelReadModel>();

        Dictionary<long, IPhotoReadModel>? photosById = null;
        if (eventData.PhotoRequested)
        {
            var photoIds = new HashSet<long>();
            foreach (var u in users.Values)
            {
                if (u.ProfilePhotoId is > 0 and var pid) photoIds.Add(pid);
            }
            foreach (var c in channels.Values)
            {
                if (c.PhotoId is > 0 and var pid) photoIds.Add(pid);
            }

            if (photoIds.Count > 0)
            {
                var photos = await photoAppService.GetListAsync(photoIds.ToList());
                photosById = photos.ToDictionary(p => p.PhotoId);
            }
        }

        IPhoto? ResolvePhoto(long? photoId)
        {
            if (!eventData.PhotoRequested || photoId is not > 0 || photosById == null)
            {
                return null;
            }

            return photosById.TryGetValue(photoId.Value, out var prm) ? photoConverter.ToPhoto(prm) : null;
        }

        foreach (var peer in eventData.Peers)
        {
            switch (peer.PeerType)
            {
                case PeerType.Channel:
                {
                    channels.TryGetValue(peer.PeerId, out var ch);
                    result.Add(new TRequestedPeerChannel
                    {
                        ChannelId = peer.PeerId,
                        Title = eventData.NameRequested ? ch?.Title : null,
                        Username = eventData.UsernameRequested && !string.IsNullOrEmpty(ch?.UserName) ? ch.UserName : null,
                        Photo = ResolvePhoto(ch?.PhotoId)
                    });
                    break;
                }
                case PeerType.Chat:
                {
                    result.Add(new TRequestedPeerChat
                    {
                        ChatId = peer.PeerId
                    });
                    break;
                }
                default:
                {
                    users.TryGetValue(peer.PeerId, out var u);
                    result.Add(new TRequestedPeerUser
                    {
                        UserId = peer.PeerId,
                        FirstName = eventData.NameRequested ? u?.FirstName : null,
                        LastName = eventData.NameRequested && !string.IsNullOrEmpty(u?.LastName) ? u.LastName : null,
                        Username = eventData.UsernameRequested && !string.IsNullOrEmpty(u?.UserName) ? u.UserName : null,
                        Photo = ResolvePhoto(u?.ProfilePhotoId)
                    });
                    break;
                }
            }
        }

        return result;
    }
}
