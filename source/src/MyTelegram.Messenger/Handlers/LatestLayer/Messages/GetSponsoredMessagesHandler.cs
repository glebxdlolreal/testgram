using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get a list of <a href="https://corefork.telegram.org/api/sponsored-messages">sponsored messages for a peer, see here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getSponsoredMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSponsoredMessagesHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    ISponsoredMessagesService sponsoredMessagesService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetSponsoredMessages, MyTelegram.Schema.Messages.ISponsoredMessages>
{
    protected override async Task<MyTelegram.Schema.Messages.ISponsoredMessages> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetSponsoredMessages obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (obj.MsgId is <= 0)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        switch (peer!.PeerType)
        {
            case PeerType.Channel:
            {
                var channel = await channelAppService.GetAsync(peer.PeerId);
                if (channel == null || channel.IsDeleted)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                if (channel!.IsMonoforum)
                {
                    RpcErrors.RpcErrors400.ChannelMonoforumUnsupported.ThrowRpcError();
                }

                if (string.IsNullOrEmpty(channel.UserName))
                {
                    var member = await queryProcessor.ProcessAsync(
                        new GetChannelMemberByUserIdQuery(peer.PeerId, input.UserId));
                    if (member == null || member.Left || member.Kicked)
                    {
                        RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
                    }
                }

                if (channel.RestrictedSponsored)
                {
                    return new TSponsoredMessagesEmpty();
                }

                break;
            }
            case PeerType.User:
            {
                var targetUser = await userAppService.GetAsync(peer.PeerId);
                if (targetUser == null || targetUser.IsDeleted == true)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                // Sponsored messages in private chats are only shown in bots ("Bot ads" action bar).
                if (!targetUser!.Bot)
                {
                    return new TSponsoredMessagesEmpty();
                }

                break;
            }
            default:
                return new TSponsoredMessagesEmpty();
        }

        // Premium users do not see ads unless they explicitly enabled sponsored messages via account.toggleSponsoredMessages.
        var selfUser = await userAppService.GetAsync(input.UserId);
        if (selfUser?.Premium == true && !await sponsoredMessagesService.IsSponsoredEnabledForUserAsync(input.UserId))
        {
            return new TSponsoredMessagesEmpty();
        }

        var campaigns = await sponsoredMessagesService.GetActiveForPeerAsync(peer, CurrentDate);
        if (campaigns.Count == 0)
        {
            return new TSponsoredMessagesEmpty();
        }

        var messages = new TVector<ISponsoredMessage>();
        foreach (var campaign in campaigns)
        {
            // MinDisplayDuration and MaxDisplayDuration share flag bit 15 in TSponsoredMessage;
            // only populate them when both are specified.
            int? minDisplay = null;
            int? maxDisplay = null;
            if (campaign.MinDisplayDuration.HasValue && campaign.MaxDisplayDuration.HasValue)
            {
                minDisplay = campaign.MinDisplayDuration;
                maxDisplay = campaign.MaxDisplayDuration;
            }

            messages.Add(new TSponsoredMessage
            {
                Recommended = campaign.Recommended,
                CanReport = campaign.CanReport,
                RandomId = campaign.RandomId,
                Url = campaign.Url,
                Title = campaign.Title,
                Message = campaign.Message,
                ButtonText = string.IsNullOrEmpty(campaign.ButtonText) ? "Open" : campaign.ButtonText,
                SponsorInfo = campaign.SponsorInfo,
                AdditionalInfo = campaign.AdditionalInfo,
                MinDisplayDuration = minDisplay,
                MaxDisplayDuration = maxDisplay
            });
        }

        return new TSponsoredMessages
        {
            Messages = messages,
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>()
        };
    }
}