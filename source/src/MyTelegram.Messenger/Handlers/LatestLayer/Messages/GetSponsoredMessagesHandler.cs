using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Documents;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get a list of <a href="https://corefork.telegram.org/api/sponsored-messages">sponsored messages for a peer, see here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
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
    ISponsoredMessagesService sponsoredMessagesService,
    IPhotoAppService photoAppService,
    ILayeredService<IPhotoConverter> photoLayeredService,
    IDocumentReader documentReader,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetSponsoredMessages, MyTelegram.Schema.Messages.ISponsoredMessages>
{
    private const int DefaultVideoMinDisplayDuration = 5;
    private const int DefaultVideoMaxDisplayDuration = 15;
    private const int DefaultVideoStartDelay = 5;
    private const int DefaultVideoBetweenDelay = 10;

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

        var forVideo = obj.MsgId.HasValue;
        IChannelReadModel? channel = null;

        switch (peer!.PeerType)
        {
            case PeerType.Channel:
            {
                channel = await channelAppService.GetAsync(peer.PeerId);
                if (channel == null || channel.IsDeleted)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                if (channel!.IsMonoforum)
                {
                    RpcErrors.RpcErrors400.ChannelMonoforumUnsupported.ThrowRpcError();
                }

                var isPrivate = string.IsNullOrEmpty(channel.UserName);
                var member = await queryProcessor.ProcessAsync(
                    new GetChannelMemberByUserIdQuery(peer.PeerId, input.UserId));
                if (isPrivate)
                {
                    if (member == null || member.Left || member.Kicked)
                    {
                        RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
                    }
                }
                else if (member?.Kicked == true)
                {
                    RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
                }

                // Sponsored messages are shown in broadcast channels, never in megagroups/supergroups.
                if (!channel.Broadcast)
                {
                    if (forVideo)
                    {
                        RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                    }

                    return new TSponsoredMessagesEmpty();
                }

                if (channel.RestrictedSponsored)
                {
                    return new TSponsoredMessagesEmpty();
                }

                if (forVideo)
                {
                    var messageReadModel = await queryProcessor.ProcessAsync(
                        new GetMessageByIdQuery(MessageId.Create(peer.PeerId, obj.MsgId!.Value).Value));
                    if (messageReadModel == null)
                    {
                        RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
                    }

                    if (!IsVideoMessage(messageReadModel!))
                    {
                        return new TSponsoredMessagesEmpty();
                    }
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

                if (forVideo)
                {
                    RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
                }

                // Sponsored messages in private chats are only shown in bots ("Bot ads" action bar).
                if (!targetUser!.Bot)
                {
                    return new TSponsoredMessagesEmpty();
                }

                break;
            }
            default:
                if (forVideo)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                return new TSponsoredMessagesEmpty();
        }

        // Premium users do not see ads unless they explicitly enabled sponsored messages via account.toggleSponsoredMessages.
        var selfUser = await userAppService.GetAsync(input.UserId);
        if (selfUser?.Premium == true && !await sponsoredMessagesService.IsSponsoredEnabledForUserAsync(input.UserId))
        {
            return new TSponsoredMessagesEmpty();
        }

        var campaigns = await sponsoredMessagesService.GetActiveForPeerAsync(peer, CurrentDate, forVideo, input.UserId);

        // Per https://corefork.telegram.org/api/sponsored-messages#testing-sponsored-messages,
        // https://t.me/SecretAdTestChannel always returns a test sponsored message unless hidden by the user.
        if (campaigns.Count == 0 &&
            channel != null &&
            string.Equals(channel.UserName, SponsoredMessagesService.SecretAdTestChannelUsername, StringComparison.OrdinalIgnoreCase))
        {
            var testCampaign = SponsoredMessagesService.BuildSecretAdTestCampaign(peer.PeerId, forVideo);
            if (!await sponsoredMessagesService.IsHiddenForUserAsync(input.UserId, testCampaign.RandomId))
            {
                campaigns = [testCampaign];
            }
        }

        if (campaigns.Count == 0)
        {
            return new TSponsoredMessagesEmpty();
        }

        var allowMedia = !forVideo && peer.PeerType == PeerType.Channel;
        var photoMap = await LoadPhotosAsync(campaigns, allowMedia);
        var documentMap = await LoadDocumentsAsync(campaigns, allowMedia);
        var photoConverter = photoLayeredService.GetConverter(input.Layer);

        var messages = new TVector<ISponsoredMessage>();
        var mentionedChannelIds = new HashSet<long>();
        var mentionedUserIds = new HashSet<long>();
        int? postsBetween = null;
        int? startDelay = null;
        int? betweenDelay = null;

        foreach (var campaign in campaigns)
        {
            if (campaign.RandomId is not { Length: > 0 })
            {
                continue;
            }

            // Wildcard campaigns (PeerId == 0) can be shown across multiple channels/bots; remember which
            // peer displayed this ad to the caller so viewSponsoredMessage attributes impressions/revenue.
            if (campaign.PeerId == 0 && input.UserId > 0)
            {
                await sponsoredMessagesService.RememberDeliveryPeerAsync(input.UserId, campaign.RandomId, peer, CurrentDate);
            }

            var entities = ResolveEntities(campaign);
            if (entities != null)
            {
                foreach (var entity in entities)
                {
                    if (entity is TMessageEntityMentionName { UserId: > 0 } mentionName)
                    {
                        mentionedUserIds.Add(mentionName.UserId);
                    }
                }
            }

            if (campaign.MentionedChannelIds != null)
            {
                foreach (var chId in campaign.MentionedChannelIds)
                {
                    if (chId > 0)
                    {
                        mentionedChannelIds.Add(chId);
                    }
                }
            }

            if (campaign.MentionedUserIds != null)
            {
                foreach (var uId in campaign.MentionedUserIds)
                {
                    if (uId > 0)
                    {
                        mentionedUserIds.Add(uId);
                    }
                }
            }

            var photo = ResolvePhoto(campaign, photoMap, photoConverter);
            var media = allowMedia ? ResolveMedia(campaign, photoMap, documentMap, photoConverter) : null;
            IPeerColor? color = campaign.ColorId.HasValue || campaign.BackgroundEmojiId.HasValue
                ? new TPeerColor
                {
                    Color = campaign.ColorId,
                    BackgroundEmojiId = campaign.BackgroundEmojiId
                }
                : null;

            // TDLib invariants (SponsoredMessageManager.cpp):
            // - Video ads MUST be text-only (media=null) with min_display_duration > 0 and max_display_duration >= min.
            // - Regular ads MUST NOT set min_display_duration / max_display_duration (both null) nor start_delay / between_delay.
            int? minDisplay = null;
            int? maxDisplay = null;
            if (forVideo)
            {
                var min = campaign.MinDisplayDuration is > 0
                    ? campaign.MinDisplayDuration.Value
                    : DefaultVideoMinDisplayDuration;
                var max = campaign.MaxDisplayDuration is int m && m >= min
                    ? m
                    : Math.Max(min, DefaultVideoMaxDisplayDuration);
                minDisplay = min;
                maxDisplay = max;

                startDelay ??= campaign.StartDelay is >= 0 ? campaign.StartDelay.Value : DefaultVideoStartDelay;
                betweenDelay ??= campaign.BetweenDelay is >= 0 ? campaign.BetweenDelay.Value : DefaultVideoBetweenDelay;
            }
            else if (peer.PeerType == PeerType.Channel && !postsBetween.HasValue && campaign.PostsBetween is > 0)
            {
                postsBetween = campaign.PostsBetween.Value;
            }

            messages.Add(new TSponsoredMessage
            {
                Recommended = campaign.Recommended,
                CanReport = campaign.CanReport,
                RandomId = campaign.RandomId,
                Url = campaign.Url ?? string.Empty,
                Title = campaign.Title ?? string.Empty,
                Message = campaign.Message ?? string.Empty,
                Entities = entities is { Count: > 0 } ? entities : null,
                Photo = photo,
                Media = media,
                Color = color,
                ButtonText = string.IsNullOrEmpty(campaign.ButtonText) ? "Open" : campaign.ButtonText,
                SponsorInfo = string.IsNullOrEmpty(campaign.SponsorInfo) ? null : campaign.SponsorInfo,
                AdditionalInfo = string.IsNullOrEmpty(campaign.AdditionalInfo) ? null : campaign.AdditionalInfo,
                MinDisplayDuration = minDisplay,
                MaxDisplayDuration = maxDisplay
            });
        }

        if (messages.Count == 0)
        {
            return new TSponsoredMessagesEmpty();
        }

        var chats = mentionedChannelIds.Count > 0
            ? (await chatConverterService.GetChannelListAsync(input, [.. mentionedChannelIds], layer: input.Layer)) ?? []
            : [];
        var users = mentionedUserIds.Count > 0
            ? (await userConverterService.GetUserListAsync(input, [.. mentionedUserIds], layer: input.Layer)) ?? []
            : [];

        return new TSponsoredMessages
        {
            PostsBetween = forVideo ? null : postsBetween,
            StartDelay = forVideo ? startDelay ?? DefaultVideoStartDelay : null,
            BetweenDelay = forVideo ? betweenDelay ?? DefaultVideoBetweenDelay : null,
            Messages = messages,
            Chats = new TVector<IChat>(chats),
            Users = new TVector<IUser>(users)
        };
    }

    private async Task<Dictionary<long, IPhotoReadModel>> LoadPhotosAsync(
        List<SponsoredMessageDocument> campaigns,
        bool allowMedia)
    {
        var ids = new HashSet<long>();
        foreach (var c in campaigns)
        {
            if (c.PhotoId is > 0)
            {
                ids.Add(c.PhotoId.Value);
            }

            if (allowMedia && c.MediaPhotoId is > 0)
            {
                ids.Add(c.MediaPhotoId.Value);
            }
        }

        if (ids.Count == 0)
        {
            return [];
        }

        var list = await photoAppService.GetListAsync(ids);
        if (list == null || list.Count == 0)
        {
            return [];
        }

        return list.GroupBy(p => p.PhotoId).ToDictionary(g => g.Key, g => g.First());
    }

    private async Task<Dictionary<long, IDocumentReadModel>> LoadDocumentsAsync(
        List<SponsoredMessageDocument> campaigns,
        bool allowMedia)
    {
        if (!allowMedia)
        {
            return [];
        }

        var ids = campaigns
            .Where(c => c.MediaDocumentId is > 0)
            .Select(c => c.MediaDocumentId!.Value)
            .Distinct()
            .ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        return (await documentReader.GetAsync(ids)) ?? [];
    }

    private static IPhoto? ResolvePhoto(
        SponsoredMessageDocument campaign,
        Dictionary<long, IPhotoReadModel> photoMap,
        IPhotoConverter? photoConverter)
    {
        if (campaign.PhotoBytes is { Length: > 0 })
        {
            try
            {
                var decoded = campaign.PhotoBytes.ToTObject<IPhoto>();
                if (decoded is TPhoto)
                {
                    return decoded;
                }
            }
            catch
            {
                // Ignore malformed stored photo bytes
            }
        }

        if (campaign.PhotoId is > 0 &&
            photoConverter != null &&
            photoMap.TryGetValue(campaign.PhotoId.Value, out var photoReadModel))
        {
            var converted = photoConverter.ToPhoto(photoReadModel);
            if (converted is TPhoto)
            {
                return converted;
            }
        }

        return null;
    }

    private IMessageMedia? ResolveMedia(
        SponsoredMessageDocument campaign,
        Dictionary<long, IPhotoReadModel> photoMap,
        Dictionary<long, IDocumentReadModel> documentMap,
        IPhotoConverter? photoConverter)
    {
        if (campaign.MediaBytes is { Length: > 0 })
        {
            try
            {
                var decoded = campaign.MediaBytes.ToTObject<IMessageMedia>();
                var sanitized = SanitizeSponsoredMedia(decoded);
                if (sanitized != null)
                {
                    return sanitized;
                }
            }
            catch
            {
                // Ignore malformed stored media bytes
            }
        }

        if (campaign.MediaPhotoId is > 0 &&
            photoConverter != null &&
            photoMap.TryGetValue(campaign.MediaPhotoId.Value, out var photoReadModel))
        {
            var converted = photoConverter.ToPhoto(photoReadModel);
            if (converted is TPhoto)
            {
                return new TMessageMediaPhoto { Photo = converted };
            }
        }

        if (campaign.MediaDocumentId is > 0 &&
            documentMap.TryGetValue(campaign.MediaDocumentId.Value, out var docReadModel))
        {
            var mapped = documentReader.Map(docReadModel);
            if (IsAllowedSponsoredMediaDocument(mapped))
            {
                var isVideo = mapped.Attributes?.Any(a => a is TDocumentAttributeVideo { RoundMessage: false }) == true &&
                              mapped.Attributes?.Any(a => a is TDocumentAttributeAnimated) != true;
                return new TMessageMediaDocument
                {
                    Video = isVideo,
                    Document = mapped
                };
            }
        }

        return null;
    }

    private static IMessageMedia? SanitizeSponsoredMedia(IMessageMedia? media)
    {
        // Per TDLib SponsoredMessageManager.cpp: only Photo, Video, and Animation (GIF) without TTL are accepted.
        return media switch
        {
            TMessageMediaPhoto { Photo: TPhoto, TtlSeconds: null } photoMedia => photoMedia,
            TMessageMediaDocument { Document: TDocument doc, TtlSeconds: null, Round: false, Voice: false } docMedia
                when IsAllowedSponsoredMediaDocument(doc) => docMedia,
            _ => null
        };
    }

    private static bool IsAllowedSponsoredMediaDocument(TDocument document)
    {
        if (document.Attributes == null || document.Attributes.Count == 0)
        {
            return false;
        }

        var hasAnimated = document.Attributes.Any(a => a is TDocumentAttributeAnimated);
        var hasRegularVideo = document.Attributes.Any(a => a is TDocumentAttributeVideo { RoundMessage: false });
        return hasAnimated || hasRegularVideo;
    }

    private static bool IsVideoMessage(IMessageReadModel message)
    {
        var media = message.Media2;
        if (media == null && message.Media is { Length: > 0 })
        {
            try
            {
                media = message.Media.ToTObject<IMessageMedia>();
            }
            catch
            {
                media = null;
            }
        }

        if (media is TMessageMediaDocument { Round: false, Voice: false, TtlSeconds: null, Document: TDocument doc })
        {
            var attrs = doc.Attributes;
            if (attrs != null &&
                attrs.Any(a => a is TDocumentAttributeVideo { RoundMessage: false }) &&
                !attrs.Any(a => a is TDocumentAttributeAnimated))
            {
                return true;
            }
        }

        return message.MessageType == MessageType.Video;
    }

    private static TVector<IMessageEntity>? ResolveEntities(SponsoredMessageDocument campaign)
    {
        if (campaign.EntitiesBytes is { Length: > 0 })
        {
            try
            {
                var decoded = campaign.EntitiesBytes.ToTObject<TVector<IMessageEntity>>();
                if (decoded is { Count: > 0 })
                {
                    return decoded;
                }
            }
            catch
            {
                // Fall back to structured entities list
            }
        }

        if (campaign.Entities is not { Count: > 0 })
        {
            return null;
        }

        var result = new TVector<IMessageEntity>();
        foreach (var e in campaign.Entities)
        {
            if (e.Offset < 0 || e.Length <= 0 || string.IsNullOrWhiteSpace(e.Type))
            {
                continue;
            }

            IMessageEntity? mapped = e.Type.Trim().ToLowerInvariant() switch
            {
                "bold" => new TMessageEntityBold { Offset = e.Offset, Length = e.Length },
                "italic" => new TMessageEntityItalic { Offset = e.Offset, Length = e.Length },
                "underline" => new TMessageEntityUnderline { Offset = e.Offset, Length = e.Length },
                "strike" or "strikethrough" => new TMessageEntityStrike { Offset = e.Offset, Length = e.Length },
                "code" => new TMessageEntityCode { Offset = e.Offset, Length = e.Length },
                "pre" => new TMessageEntityPre { Offset = e.Offset, Length = e.Length, Language = e.Language ?? string.Empty },
                "text_url" or "texturl" when !string.IsNullOrEmpty(e.Url) =>
                    new TMessageEntityTextUrl { Offset = e.Offset, Length = e.Length, Url = e.Url },
                "url" => new TMessageEntityUrl { Offset = e.Offset, Length = e.Length },
                "mention" => new TMessageEntityMention { Offset = e.Offset, Length = e.Length },
                "mention_name" or "mentionname" when e.UserId is > 0 =>
                    new TMessageEntityMentionName { Offset = e.Offset, Length = e.Length, UserId = e.UserId.Value },
                "custom_emoji" or "customemoji" when e.DocumentId is > 0 =>
                    new TMessageEntityCustomEmoji { Offset = e.Offset, Length = e.Length, DocumentId = e.DocumentId.Value },
                "spoiler" => new TMessageEntitySpoiler { Offset = e.Offset, Length = e.Length },
                "blockquote" => new TMessageEntityBlockquote { Offset = e.Offset, Length = e.Length, Collapsed = e.Collapsed },
                "email" => new TMessageEntityEmail { Offset = e.Offset, Length = e.Length },
                "hashtag" => new TMessageEntityHashtag { Offset = e.Offset, Length = e.Length },
                "cashtag" => new TMessageEntityCashtag { Offset = e.Offset, Length = e.Length },
                "bot_command" => new TMessageEntityBotCommand { Offset = e.Offset, Length = e.Length },
                "phone" => new TMessageEntityPhone { Offset = e.Offset, Length = e.Length },
                _ => null
            };

            if (mapped != null)
            {
                result.Add(mapped);
            }
        }

        return result.Count > 0 ? result : null;
    }
}
