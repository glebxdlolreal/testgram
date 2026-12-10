using MyTelegram.Messenger.Converters.ConverterServices;
using MongoDB.Driver;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Services.Services;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyTelegram.Messenger.Services.Phone;

internal static class GroupCallStateHelper
{
    private const int DefaultGroupCallStreamDcId = 1;

    public static FilterDefinition<GroupCallDocument> Filter(TInputGroupCall call)
    {
        // Call ids are sequential and therefore guessable, so the access hash is the capability
        // token that proves the client legitimately learned of this call. Match on both.
        return Builders<GroupCallDocument>.Filter.And(
            Builders<GroupCallDocument>.Filter.Eq(g => g.CallId, call.Id),
            Builders<GroupCallDocument>.Filter.Eq(g => g.AccessHash, call.AccessHash));
    }

    /// <summary>
    /// Clients quote back whichever hash they were given: the per-session hash minted for
    /// <c>getGroupCall</c> / <c>updateGroupCall</c> / <c>updateGroupCallParticipants</c>, or the stored one
    /// carried by chat full info and service messages. Both prove the client legitimately learned of the call.
    /// </summary>
    public static FilterDefinition<GroupCallDocument> Filter(
        IInputGroupCall call,
        IRequestInput input,
        IAccessHashHelper2 accessHashHelper2)
    {
        if (call is TInputGroupCall inputGroupCall &&
            inputGroupCall.AccessHash != 0 &&
            accessHashHelper2.GenerateAccessHash(
                input.UserId,
                input.AccessHashKeyId,
                inputGroupCall.Id,
                AccessHashType.GroupCall) == inputGroupCall.AccessHash)
        {
            return Builders<GroupCallDocument>.Filter.Eq(g => g.CallId, inputGroupCall.Id);
        }

        return Filter(call, input.UserId);
    }

    public static FilterDefinition<GroupCallDocument> Filter(IInputGroupCall call, long userId)
    {
        return call switch
        {
            TInputGroupCall inputGroupCall => Filter(inputGroupCall),
            TInputGroupCallSlug slug => Builders<GroupCallDocument>.Filter.Or(
                Builders<GroupCallDocument>.Filter.Eq(g => g.InviteHash, slug.Slug),
                Builders<GroupCallDocument>.Filter.Eq(g => g.InviteLink, TelegramDeepLinkHelper.GetConferenceCallLink(slug.Slug)),
                Builders<GroupCallDocument>.Filter.Regex(g => g.InviteLink, new MongoDB.Bson.BsonRegularExpression($"/call/{System.Text.RegularExpressions.Regex.Escape(slug.Slug)}$", "i"))),
            TInputGroupCallInviteMessage inviteMessage => Builders<GroupCallDocument>.Filter.ElemMatch(
                g => g.InviteMessages,
                invite => invite.UserId == userId && invite.MessageId == inviteMessage.MsgId),
            _ => Builders<GroupCallDocument>.Filter.Eq(g => g.CallId, long.MinValue)
        };
    }

    public static async Task EnsureCanManageCallAsync(
        GroupCallDocument call,
        long userId,
        IChannelAdminRightsChecker channelAdminRightsChecker,
        RpcError? forbiddenError = null)
    {
        RpcError error = forbiddenError ?? RpcErrors.RpcErrors400.ChatAdminRequired;
        if (call.CreatorId == userId)
        {
            return;
        }

        if ((PeerType)call.PeerType == PeerType.Channel)
        {
            await channelAdminRightsChecker.CheckAdminRightAsync(
                call.PeerId,
                userId,
                rights => rights.ManageCall,
                error);
            return;
        }

        error.ThrowRpcError();
    }

    /// <summary><c>inputPeerSelf</c> resolves to <see cref="PeerType.Self"/>; a participant is stored as the user.</summary>
    public static Peer? NormalizeSelf(Peer? peer)
    {
        return peer is { PeerType: PeerType.Self } ? new Peer(PeerType.User, peer.PeerId) : peer;
    }

    public static async Task<bool> CanManageCallAsync(
        GroupCallDocument call,
        long userId,
        IChannelAdminRightsChecker channelAdminRightsChecker)
    {
        if (call.CreatorId == userId)
        {
            return true;
        }

        return (PeerType)call.PeerType == PeerType.Channel &&
               await channelAdminRightsChecker.HasChatAdminRightAsync(call.PeerId, userId, rights => rights.ManageCall);
    }

    /// <summary>
    /// Writes <paramref name="mutate"/> back only if nobody changed the call since it was read, retrying on a
    /// fresh copy otherwise, so concurrent edits and leaves do not overwrite each other's participant rows.
    /// <paramref name="mutate"/> returns false to leave the document untouched.
    /// </summary>
    public static async Task<GroupCallDocument?> UpdateWithRetryAsync(
        IMongoCollection<GroupCallDocument> collection,
        GroupCallDocument call,
        Func<GroupCallDocument, bool> mutate)
    {
        const int maxAttempts = 8;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var revision = call.Revision;
            if (!mutate(call))
            {
                return call;
            }

            call.Revision = revision + 1;
            var revisionFilter = revision == 0
                ? Builders<GroupCallDocument>.Filter.Or(
                    Builders<GroupCallDocument>.Filter.Eq(g => g.Revision, 0),
                    Builders<GroupCallDocument>.Filter.Exists(g => g.Revision, false))
                : Builders<GroupCallDocument>.Filter.Eq(g => g.Revision, revision);
            var result = await collection.ReplaceOneAsync(
                Builders<GroupCallDocument>.Filter.And(
                    Builders<GroupCallDocument>.Filter.Eq(g => g.Id, call.Id),
                    revisionFilter),
                call);
            if (result.ModifiedCount > 0 || result.MatchedCount > 0)
            {
                return call;
            }

            var fresh = await collection.Find(Builders<GroupCallDocument>.Filter.Eq(g => g.Id, call.Id))
                .FirstOrDefaultAsync();
            if (fresh == null)
            {
                return null;
            }

            call = fresh;
        }

        // Telegram answers an internal failure with a bare 500 INTERNAL.
        new RpcError(500, "INTERNAL").ThrowRpcError();
        return null;
    }

    public static TInputGroupCall ToInputGroupCall(GroupCallDocument call)
    {
        return new TInputGroupCall
        {
            Id = call.CallId,
            AccessHash = call.AccessHash
        };
    }

    public static TGroupCall ToGroupCall(
        GroupCallDocument call,
        long selfUserId,
        long? accessHash = null,
        IPeer? defaultSendAs = null)
    {
        var effectiveSendAs = defaultSendAs ??
            (call.DefaultSendAsPeerId.HasValue && call.DefaultSendAsPeerType.HasValue
                ? ToPeer((PeerType)call.DefaultSendAsPeerType.Value, call.DefaultSendAsPeerId.Value)
                : null);

        return new TGroupCall
        {
            Id = call.CallId,
            AccessHash = accessHash ?? call.AccessHash,
            // An RTMP stream's listeners are hidden and not counted (captured 2026-11-01), and only an RTMP
            // stream is served from a stream DC: Telegram leaves stream_dc_id unset for every other call.
            ParticipantsCount = call.RtmpStream ? 0 : call.Participants.Count(p => !p.Left),
            ListenersHidden = call.RtmpStream,
            Title = call.Title,
            StreamDcId = call.RtmpStream ? DefaultGroupCallStreamDcId : null,
            ScheduleDate = call.ScheduleDate,
            RecordStartDate = call.RecordStartDate,
            RecordVideoActive = call.RecordVideoActive,
            Version = call.Version,
            JoinMuted = call.JoinMuted,
            ScheduleStartSubscribed = call.ScheduleStartSubscriberIds.Contains(selfUserId),
            RtmpStream = call.RtmpStream,
            Conference = call.Conference,
            Creator = call.CreatorId == selfUserId,
            MessagesEnabled = call.MessagesEnabled,
            CanChangeJoinMuted = !call.Broadcast,
            CanChangeMessagesEnabled = true,
            CanStartVideo = true,
            UnmutedVideoCount = call.Participants.Count(p => !p.Left && !p.VideoStopped),
            UnmutedVideoLimit = 100,
            InviteLink = call.Conference ? call.InviteLink : null,
            SendPaidMessagesStars = call.SendPaidMessagesStars,
            DefaultSendAs = effectiveSendAs
        };
    }

    public static async Task<GroupCallDocument?> FindActivePeerCallAsync(
        IMongoDatabase database,
        long peerId,
        PeerType peerType)
    {
        var collection = database.GetCollection<GroupCallDocument>("group_calls");
        var filter = Builders<GroupCallDocument>.Filter.And(
            Builders<GroupCallDocument>.Filter.Eq(call => call.PeerId, peerId),
            Builders<GroupCallDocument>.Filter.Eq(call => call.PeerType, (int)peerType),
            Builders<GroupCallDocument>.Filter.Eq(call => call.Active, true),
            Builders<GroupCallDocument>.Filter.Eq(call => call.LiveStory, false));

        return await collection
            .Find(filter)
            .SortByDescending(call => call.Date)
            .FirstOrDefaultAsync();
    }

    public static void ApplyActiveCallToChatFull(
        MyTelegram.Schema.Messages.IChatFull chatFull,
        GroupCallDocument call,
        long selfUserId,
        IPeer? savedDefaultJoinAs = null)
    {
        var inputCall = ToInputGroupCall(call);
        var defaultJoinAs = savedDefaultJoinAs ?? new TPeerUser { UserId = selfUserId };

        switch (chatFull.FullChat)
        {
            case TChannelFull channelFull:
                channelFull.Call = inputCall;
                channelFull.GroupcallDefaultJoinAs = defaultJoinAs;
                break;
            case MyTelegram.Schema.TChatFull basicChatFull:
                basicChatFull.Call = inputCall;
                basicChatFull.GroupcallDefaultJoinAs = defaultJoinAs;
                break;
        }

        var hasMedia = call.RtmpStream || call.Participants.Any(participant => !participant.Left);
        foreach (var chat in chatFull.Chats)
        {
            switch (chat)
            {
                case TChannel channel when call.PeerType == (int)PeerType.Channel && channel.Id == call.PeerId:
                    channel.CallActive = true;
                    channel.CallNotEmpty = hasMedia;
                    break;
                case TChat basicChat when call.PeerType == (int)PeerType.Chat && basicChat.Id == call.PeerId:
                    basicChat.CallActive = true;
                    basicChat.CallNotEmpty = hasMedia;
                    break;
            }
        }
    }

    /// <summary>The join-as peer the user saved with <c>phone.saveDefaultGroupCallJoinAs</c> for this chat.</summary>
    public static async Task<IPeer?> GetSavedDefaultJoinAsAsync(
        IMongoDatabase database,
        long userId,
        PeerType peerType,
        long peerId)
    {
        var saved = await database.GetCollection<DefaultGroupCallJoinAsDocument>("default_group_call_join_as")
            .Find(document => document.Id == $"{userId}:{(int)peerType}:{peerId}")
            .FirstOrDefaultAsync();

        return saved == null ? null : ToPeer((PeerType)saved.JoinAsPeerType, saved.JoinAsPeerId);
    }

    /// <summary>Per-user default <c>send_as</c> saved via <c>phone.saveDefaultSendAs</c> for a group call.</summary>
    public static async Task<IPeer?> GetSavedDefaultSendAsAsync(
        IMongoDatabase database,
        long callId,
        long userId)
    {
        var saved = await database.GetCollection<GroupCallUserSendAsDocument>("group_call_user_send_as")
            .Find(document => document.Id == $"{callId}:{userId}")
            .FirstOrDefaultAsync();

        return saved == null ? null : ToPeer((PeerType)saved.SendAsPeerType, saved.SendAsPeerId);
    }

    /// <summary>
    /// Verifies that <paramref name="userId"/> is authorized to act as <paramref name="peer"/>
    /// (either themselves or a channel they administer).
    /// </summary>
    public static async Task EnsureAuthorizedPeerIdentityAsync(
        Peer? peer,
        long userId,
        IChannelAdminRightsChecker channelAdminRightsChecker,
        RpcError invalidError)
    {
        var normalized = NormalizeSelf(peer);
        if (normalized == null)
        {
            invalidError.ThrowRpcError();
            return;
        }

        if (normalized.PeerType == PeerType.User)
        {
            if (normalized.PeerId != userId)
            {
                invalidError.ThrowRpcError();
            }

            return;
        }

        if (normalized.PeerType == PeerType.Channel &&
            await channelAdminRightsChecker.HasChatAdminRightAsync(normalized.PeerId, userId, _ => true))
        {
            return;
        }

        invalidError.ThrowRpcError();
    }

    /// <summary>
    /// Validates the E2E conference blockchain block &amp; public key passed to <c>phone.createConferenceCall</c>.
    /// </summary>
    public static void ValidateConferenceJoinMaterial(ReadOnlyMemory<byte>? publicKey, ReadOnlyMemory<byte>? block)
    {
        if (publicKey.HasValue && publicKey.Value.Length != 32)
        {
            RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
        }

        if (block.HasValue)
        {
            var span = block.Value.Span;
            if (span.IsEmpty || span.Length > 1_048_576)
            {
                RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
            }

            if (span.Length >= 32)
            {
                var allZero = true;
                for (var i = 0; i < span.Length; i++)
                {
                    if (span[i] != 0)
                    {
                        allZero = false;
                        break;
                    }
                }

                if (allZero)
                {
                    RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
                }
            }
        }
    }

    /// <summary>
    /// Aggregates paid group-call Star donations for <paramref name="call"/> from <c>group_call_donors</c>
    /// (and falls back to <c>group_call_messages</c> / embedded messages if no donor ledger rows exist yet).
    /// </summary>
    public static async Task<MyTelegram.Schema.Phone.TGroupCallStars> BuildGroupCallStarsAsync(
        IMongoDatabase database,
        GroupCallDocument call,
        IRequestInput input,
        IUserConverterService? userConverterService,
        IChatConverterService? chatConverterService)
    {
        var donorsCollection = database.GetCollection<GroupCallDonorDocument>("group_call_donors");
        var donors = await donorsCollection
            .Find(d => d.CallId == call.CallId && d.Stars > 0)
            .ToListAsync();

        if (donors.Count == 0)
        {
            var storedMessages = await database.GetCollection<GroupCallStoredMessageDocument>("group_call_messages")
                .Find(m => m.CallId == call.CallId && !m.Deleted && m.PaidMessageStars > 0)
                .ToListAsync();

            var grouped = new Dictionary<string, GroupCallDonorDocument>(StringComparer.Ordinal);
            if (storedMessages.Count > 0)
            {
                foreach (var msg in storedMessages)
                {
                    var stars = msg.PaidMessageStars.GetValueOrDefault();
                    if (stars <= 0) continue;
                    var key = $"{msg.FromPeerType}:{msg.FromPeerId}";
                    if (!grouped.TryGetValue(key, out var entry))
                    {
                        entry = new GroupCallDonorDocument
                        {
                            Id = $"{call.CallId}:{key}",
                            CallId = call.CallId,
                            UserId = msg.SenderUserId > 0 ? msg.SenderUserId : (msg.FromPeerType == (int)PeerType.User ? msg.FromPeerId : 0),
                            PeerId = msg.FromPeerId,
                            PeerType = msg.FromPeerType,
                            Anonymous = false,
                            Stars = 0,
                            LastDate = msg.Date
                        };
                        grouped[key] = entry;
                    }

                    entry.Stars += stars;
                    if (msg.Date > entry.LastDate) entry.LastDate = msg.Date;
                }
            }
            else
            {
                foreach (var msg in call.Messages)
                {
                    var stars = msg.PaidMessageStars.GetValueOrDefault();
                    if (msg.Deleted || stars <= 0) continue;
                    var key = $"{msg.FromPeerType}:{msg.FromPeerId}";
                    if (!grouped.TryGetValue(key, out var entry))
                    {
                        entry = new GroupCallDonorDocument
                        {
                            Id = $"{call.CallId}:{key}",
                            CallId = call.CallId,
                            UserId = msg.FromPeerType == (int)PeerType.User ? msg.FromPeerId : 0,
                            PeerId = msg.FromPeerId,
                            PeerType = msg.FromPeerType,
                            Anonymous = false,
                            Stars = 0,
                            LastDate = msg.Date
                        };
                        grouped[key] = entry;
                    }

                    entry.Stars += stars;
                    if (msg.Date > entry.LastDate) entry.LastDate = msg.Date;
                }
            }

            donors = grouped.Values.ToList();
        }

        var ordered = donors
            .Where(d => d.Stars > 0)
            .OrderByDescending(d => d.Stars)
            .ThenByDescending(d => d.LastDate)
            .ToList();

        var totalStars = ordered.Sum(d => d.Stars);
        var topList = ordered.Take(100).ToList();
        var myDonor = ordered.FirstOrDefault(d => d.UserId == input.UserId ||
                                                  (!d.Anonymous && d.PeerType == (int)PeerType.User && d.PeerId == input.UserId));
        if (myDonor != null && !topList.Contains(myDonor))
        {
            topList.Add(myDonor);
        }

        var topDonors = new TVector<IGroupCallDonor>();
        var userIds = new List<long>();
        var channelIds = new List<long>();

        for (var i = 0; i < topList.Count; i++)
        {
            var donor = topList[i];
            var isMy = donor.UserId == input.UserId ||
                       (!donor.Anonymous && donor.PeerType == (int)PeerType.User && donor.PeerId == input.UserId);
            IPeer? peerId = null;
            if (!donor.Anonymous && donor.PeerId.HasValue && donor.PeerType.HasValue)
            {
                var pt = (PeerType)donor.PeerType.Value;
                peerId = ToPeer(pt, donor.PeerId.Value);
                if (pt == PeerType.User)
                {
                    userIds.Add(donor.PeerId.Value);
                }
                else if (pt == PeerType.Channel)
                {
                    channelIds.Add(donor.PeerId.Value);
                }
            }

            topDonors.Add(new TGroupCallDonor
            {
                Top = i < 3,
                My = isMy,
                PeerId = peerId,
                Stars = donor.Stars
            });
        }

        TVector<IUser> users;
        TVector<IChat> chats;
        if (userConverterService != null && chatConverterService != null)
        {
            (users, chats) = await LoadUsersAndChatsAsync(input, userConverterService, chatConverterService, userIds, channelIds);
        }
        else
        {
            users = new TVector<IUser>();
            chats = new TVector<IChat>();
        }

        return new MyTelegram.Schema.Phone.TGroupCallStars
        {
            TotalStars = totalStars,
            TopDonors = topDonors,
            Chats = chats,
            Users = users
        };
    }

    public static async Task SendGroupCallServiceMessageAsync(
        IMessageAppService messageAppService,
        IRequestInput input,
        GroupCallDocument call,
        IMessageAction action)
    {
        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            new Peer((PeerType)call.PeerType, call.PeerId),
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action);

        await messageAppService.SendMessageAsync([sendInput]);
    }

    public static TGroupCallDiscarded ToDiscardedGroupCall(GroupCallDocument call, int date)
    {
        return new TGroupCallDiscarded
        {
            Id = call.CallId,
            AccessHash = call.AccessHash,
            Duration = GetCallDuration(call, date)
        };
    }

    public static int GetCallDuration(GroupCallDocument call, int date)
    {
        return Math.Max(1, date - call.Date);
    }

    public static TGroupCallParticipant ToParticipant(
        GroupCallParticipantDoc participant,
        long selfUserId,
        IPeerHelper peerHelper,
        bool justJoined = false,
        GroupCallDocument? call = null,
        bool versioned = false)
    {
        return new TGroupCallParticipant
        {
            Peer = peerHelper.ToPeer((PeerType)participant.PeerType, participant.PeerId),
            Source = participant.Source,
            Date = participant.Date,
            ActiveDate = participant.Date,
            Muted = participant.Muted,
            // Telegram sets can_self_unmute only on a muted participant who is allowed to speak.
            CanSelfUnmute = !participant.Left && participant.Muted && !participant.MutedByAdmin,
            JustJoined = justJoined,
            Self = call == null
                ? IsParticipantControlledByUser(participant, selfUserId)
                : IsParticipantControlledByUser(call, participant, selfUserId),
            Left = participant.Left,
            // Set for everyone in the call, whether or not their camera is on.
            VideoJoined = !participant.Left,
            Volume = participant.Volume,
            VolumeByAdmin = !participant.Left && !participant.VolumeBySelf,
            Video = participant.Left || participant.VideoStopped
                ? null
                : ToParticipantVideo(participant.VideoEndpoint, participant.ParamsJson, participant.VideoPaused),
            Presentation = participant.Left
                ? null
                : ToParticipantVideo(participant.PresentationEndpoint, participant.PresentationParamsJson, participant.PresentationPaused),
            RaiseHandRating = participant.RaiseHand ? participant.Date : null,
            // Only join and leave change the participant list, so only they are versioned.
            Versioned = versioned
        };
    }

    /// <summary>
    /// A participant's camera or screen-share video as other clients need it: the SFU endpoint and the
    /// SSRC groups (SIM, FID) the client advertised in its join params. tgcalls renders the first SSRC of
    /// the SIM group (or of the only group).
    /// </summary>
    public static TGroupCallParticipantVideo? ToParticipantVideo(string? endpoint, string? paramsJson, bool paused)
    {
        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrWhiteSpace(paramsJson))
        {
            return null;
        }

        var groups = new List<IGroupCallParticipantVideoSourceGroup>();
        try
        {
            using var document = JsonDocument.Parse(paramsJson);
            if (document.RootElement.TryGetProperty("ssrc-groups", out var ssrcGroups) &&
                ssrcGroups.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in ssrcGroups.EnumerateArray())
                {
                    if (!group.TryGetProperty("semantics", out var semantics) ||
                        !group.TryGetProperty("sources", out var sources) ||
                        sources.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    groups.Add(new TGroupCallParticipantVideoSourceGroup
                    {
                        Semantics = semantics.GetString() ?? string.Empty,
                        Sources = new TVector<int>(sources.EnumerateArray()
                            .Where(source => source.ValueKind == JsonValueKind.Number)
                            .Select(source => (int)source.GetInt64()))
                    });
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return groups.Count == 0
            ? null
            : new TGroupCallParticipantVideo
            {
                Endpoint = endpoint,
                SourceGroups = new TVector<IGroupCallParticipantVideoSourceGroup>(groups),
                Paused = paused
            };
    }

    public static TUpdateGroupCall CreateCallUpdate(
        GroupCallDocument call,
        long selfUserId,
        IPeerHelper peerHelper)
    {
        return new TUpdateGroupCall
        {
            LiveStory = call.LiveStory,
            Peer = peerHelper.ToPeer((PeerType)call.PeerType, call.PeerId),
            Call = ToGroupCall(call, selfUserId)
        };
    }

    public static IUpdate CreatePeerChangedUpdate(GroupCallDocument call)
    {
        return (PeerType)call.PeerType switch
        {
            PeerType.Channel => new TUpdateChannel { ChannelId = call.PeerId },
            PeerType.Chat => new TUpdateChat { ChatId = call.PeerId },
            _ => new TUpdateUser { UserId = call.PeerId }
        };
    }

    public static TUpdateGroupCallParticipants CreateParticipantsUpdate(
        GroupCallDocument call,
        long selfUserId,
        IPeerHelper peerHelper,
        IEnumerable<GroupCallParticipantDoc> participants,
        bool justJoined = false,
        bool versioned = false)
    {
        return new TUpdateGroupCallParticipants
        {
            Call = ToInputGroupCall(call),
            Participants = new TVector<IGroupCallParticipant>(
                participants.Select(p => (IGroupCallParticipant)ToParticipant(p, selfUserId, peerHelper, justJoined, call,
                    // An RTMP stream has no participant list to version: its join update is unversioned.
                    !call.RtmpStream && (versioned || justJoined || p.Left)))),
            Version = call.Version
        };
    }

    public static TUpdateGroupCallChainBlocks CreateChainBlocksUpdate(
        GroupCallDocument call,
        int subChainId,
        IEnumerable<byte[]> blocks,
        int nextOffset)
    {
        return new TUpdateGroupCallChainBlocks
        {
            Call = ToInputGroupCall(call),
            SubChainId = subChainId,
            Blocks = new TVector<ReadOnlyMemory<byte>>(blocks.Select(block => (ReadOnlyMemory<byte>)block).ToList()),
            NextOffset = nextOffset
        };
    }

    public static TUpdateGroupCallMessage CreateMessageUpdate(GroupCallDocument call, IGroupCallMessage message)
    {
        return new TUpdateGroupCallMessage
        {
            Call = ToInputGroupCall(call),
            Message = message
        };
    }

    public static TUpdateGroupCallEncryptedMessage CreateEncryptedMessageUpdate(
        GroupCallDocument call,
        IPeer fromId,
        ReadOnlyMemory<byte> encryptedMessage)
    {
        return new TUpdateGroupCallEncryptedMessage
        {
            Call = ToInputGroupCall(call),
            FromId = fromId,
            EncryptedMessage = encryptedMessage
        };
    }

    public static TUpdateDeleteGroupCallMessages CreateDeleteMessagesUpdate(
        GroupCallDocument call,
        IEnumerable<int> messageIds)
    {
        return new TUpdateDeleteGroupCallMessages
        {
            Call = ToInputGroupCall(call),
            Messages = new TVector<int>(messageIds)
        };
    }

    public static IReadOnlyList<byte[]> GetChainBlocksPage(
        GroupCallDocument call,
        int subChainId,
        int offset,
        int limit,
        out int nextOffset)
    {
        var blocks = call.ChainBlocks
            .Where(block => block.SubChainId == subChainId)
            .Select(block => block.Block)
            .ToList();

        var normalizedLimit = limit > 0 ? Math.Min(limit, 100) : 100;
        var normalizedOffset = offset < 0
            ? Math.Max(0, blocks.Count - normalizedLimit)
            : Math.Min(offset, blocks.Count);
        var page = blocks.Skip(normalizedOffset).Take(normalizedLimit).ToList();
        nextOffset = normalizedOffset + page.Count;
        return page;
    }

    public static IEnumerable<long> GetParticipantUserIds(GroupCallDocument call)
    {
        var participantUserIds = call.Participants
            .Where(participant => participant.PeerType == (int)PeerType.User && !participant.Left)
            .Select(participant => participant.PeerId);
        var joinedUserIds = call.Participants
            .Where(participant => participant.UserId > 0 && !participant.Left)
            .Select(participant => participant.UserId);

        return participantUserIds.Concat(joinedUserIds).Distinct();
    }

    public static bool IsJoinedByUser(GroupCallDocument call, long userId)
    {
        return FindParticipantByUser(call, userId) != null;
    }

    public static GroupCallParticipantDoc? FindParticipantByUser(GroupCallDocument call, long userId, int? source = null)
    {
        if (userId <= 0)
        {
            return null;
        }

        return call.Participants.FirstOrDefault(participant =>
            !participant.Left &&
            (!source.HasValue || participant.Source == source.Value) &&
            IsParticipantControlledByUser(call, participant, userId));
    }

    public static bool IsParticipantControlledByUser(
        GroupCallParticipantDoc participant,
        long userId)
    {
        return participant.UserId == userId ||
               (participant.PeerType == (int)PeerType.User && participant.PeerId == userId);
    }

    public static bool IsParticipantControlledByUser(
        GroupCallDocument call,
        GroupCallParticipantDoc participant,
        long userId)
    {
        return IsParticipantControlledByUser(participant, userId) ||
               (participant.UserId == 0 &&
                call.CreatorId == userId &&
                participant.PeerId == call.PeerId &&
                participant.PeerType == call.PeerType);
    }

    public static IEnumerable<long> GetCallUserRecipientIds(
        GroupCallDocument call,
        IEnumerable<long>? extraUserIds = null,
        bool includeInvited = false)
    {
        var ids = GetParticipantUserIds(call)
            .Append(call.CreatorId);

        if (includeInvited)
        {
            ids = ids.Concat(call.InvitedUserIds);
        }

        if (extraUserIds != null)
        {
            ids = ids.Concat(extraUserIds);
        }

        return ids.Where(id => id > 0).Distinct();
    }

    public static async Task PushUpdatesToUserIdsAsync(
        IObjectMessageSender objectMessageSender,
        IEnumerable<long> userIds,
        IUpdates updates,
        long? excludeUserId = null)
    {
        foreach (var userId in userIds.Where(id => id > 0).Distinct())
        {
            if (excludeUserId.HasValue && userId == excludeUserId.Value)
            {
                continue;
            }

            await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), updates);
        }
    }

    public static async Task PushUpdatesToCallSubscribersAsync(
        IObjectMessageSender objectMessageSender,
        GroupCallDocument call,
        IUpdates updates,
        long? excludeUserId = null,
        IEnumerable<long>? extraUserIds = null)
    {
        await PushUpdatesToUserIdsAsync(
            objectMessageSender,
            GetCallUserRecipientIds(call, extraUserIds, includeInvited: true),
            updates,
            excludeUserId);

        if (call.PeerType != (int)PeerType.User)
        {
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer((PeerType)call.PeerType, call.PeerId),
                updates,
                excludeUserId: excludeUserId);
        }
    }

    public static long CreateAccessHash()
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        RandomNumberGenerator.Fill(bytes);
        var accessHash = BitConverter.ToInt64(bytes) & long.MaxValue;
        return accessHash == 0 ? 1 : accessHash;
    }

    /// <summary>
    /// The connection parameters a joined client needs. RTMP calls are played in stream mode
    /// (<c>{"stream":true,"rtmp":true}</c>, see https://corefork.telegram.org/api/group-calls#detecting-stream-mode).
    /// Every other call needs the Jingle transport of the media server (<see cref="CreateSfuConnectionUpdate"/>),
    /// so null is returned for it here.
    /// </summary>
    /// <param name="withRtmpCredentials">Whether the joiner manages the call: Telegram hands those the
    /// stream's RTMP URL and key in the connection too.</param>
    public static TUpdateGroupCallConnection? CreateConnectionUpdate(
        GroupCallDocument call,
        bool presentation = false,
        bool withRtmpCredentials = false)
    {
        if (!call.RtmpStream)
        {
            return null;
        }

        var stream = new Dictionary<string, object?>
        {
            ["stream"] = true,
            ["rtmp"] = true
        };
        if (withRtmpCredentials && !string.IsNullOrEmpty(call.RtmpUrl) && !string.IsNullOrEmpty(call.RtmpStreamKey))
        {
            stream["rtmp_stream_url"] = call.RtmpUrl;
            stream["rtmp_stream_key"] = call.RtmpStreamKey;
        }

        var streamJson = System.Text.Json.JsonSerializer.Serialize(stream);

        return new TUpdateGroupCallConnection
        {
            Presentation = presentation,
            Params = new TDataJSON { Data = streamJson }
        };
    }

    /// <summary>
    /// The connection parameters for a call carried by the SFU, in the shape Telegram's own SFU answers
    /// (captured 2026-11-01): its Jingle <c>transport</c>, the <c>audio</c> payload types and header
    /// extensions, and the <c>video</c> section with the participant's endpoint and server_sources.
    /// tgcalls reads <c>transport</c> and <c>video</c>.
    /// </summary>
    public static TUpdateGroupCallConnection CreateSfuConnectionUpdate(
        GroupCallMediaJoinResult joined,
        bool presentation = false)
    {
        var connection = new System.Text.Json.Nodes.JsonObject
        {
            ["transport"] = joined.Transport.DeepClone(),
            ["audio"] = System.Text.Json.Nodes.JsonNode.Parse(SfuAudioDescription)
        };
        if (joined.Video != null)
        {
            connection["video"] = joined.Video.DeepClone();
        }

        return new TUpdateGroupCallConnection
        {
            Presentation = presentation,
            Params = new TDataJSON { Data = connection.ToJsonString() }
        };
    }

    private const string SfuAudioDescription = """
        {"payload-types":[{"id":111,"name":"opus","clockrate":48000,"channels":2,"parameters":{"minptime":10,"useinbandfec":1},"rtcp-fbs":[{"type":"transport-cc"}]},{"id":126,"name":"telephone-event","clockrate":8000,"channels":1}],"rtp-hdrexts":[{"id":1,"uri":"urn:ietf:params:rtp-hdrext:ssrc-audio-level"},{"id":2,"uri":"http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time"},{"id":3,"uri":"http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01"}]}
        """;

    public static int CreateParticipantSource(string? paramsJson, GroupCallDocument call, long userId)
    {
        var source = TryReadSsrc(paramsJson, true) ?? Random.Shared.Next(100000, 999999);
        if (call.Participants.Any(p =>
                !p.Left &&
                p.Source == source &&
                !IsParticipantControlledByUser(call, p, userId)))
        {
            RpcErrors.RpcErrors400.GroupcallSsrcDuplicateMuch.ThrowRpcError();
        }

        return source;
    }

    public static HashSet<int> GetForwardedSources(IEnumerable<GroupCallParticipantDoc> participants)
    {
        var sources = new HashSet<int>();
        foreach (var participant in participants)
        {
            sources.Add(participant.Source);
            AddSourcesFromParams(participant.ParamsJson, sources, false);
            AddSourcesFromParams(participant.PresentationParamsJson, sources, false);
        }

        return sources;
    }

    /// <summary>
    /// The users and chats a call response refers to: user participants (and other user ids) go to
    /// <c>users</c>, join-as channels and the call's own channel go to <c>chats</c>, loaded in one batch each.
    /// </summary>
    public static async Task<(TVector<IUser> Users, TVector<IChat> Chats)> LoadUsersAndChatsAsync(
        IRequestInput input,
        IUserConverterService userConverterService,
        IChatConverterService chatConverterService,
        IEnumerable<long> userIds,
        IEnumerable<long> channelIds)
    {
        var userIdList = userIds.Where(id => id > 0).Distinct().ToList();
        var channelIdList = channelIds.Where(id => id > 0).Distinct().ToList();
        var users = userIdList.Count == 0
            ? null
            : await userConverterService.GetUserListAsync(input, userIdList, false, false);
        var chats = channelIdList.Count == 0
            ? null
            : await chatConverterService.GetChannelListAsync(input, channelIdList);

        return (new TVector<IUser>(users ?? []), new TVector<IChat>(chats ?? []));
    }

    public static IEnumerable<long> GetParticipantChannelIds(IEnumerable<GroupCallParticipantDoc> participants)
    {
        return participants
            .Where(participant => participant.PeerType == (int)PeerType.Channel)
            .Select(participant => participant.PeerId);
    }

    public static IEnumerable<long> GetParticipantPeerUserIds(IEnumerable<GroupCallParticipantDoc> participants)
    {
        return participants
            .Where(participant => participant.PeerType == (int)PeerType.User)
            .Select(participant => participant.PeerId);
    }

    public static TUpdates Updates(params IUpdate[] updates)
    {
        return new TUpdates
        {
            Updates = new TVector<IUpdate>(updates),
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = CurrentDate()
        };
    }

    public static int CurrentDate()
    {
        return (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public static int ParseOffset(string? offset)
    {
        return int.TryParse(offset, out var value) && value > 0 ? value : 0;
    }

    public static string CreateInviteHash()
    {
        return Guid.NewGuid().ToString("N")[..22];
    }

    private static int? TryReadSsrc(string? paramsJson, bool throwOnInvalid)
    {
        if (string.IsNullOrWhiteSpace(paramsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(paramsJson);
            if (document.RootElement.TryGetProperty("ssrc", out var ssrc) &&
                ssrc.ValueKind == JsonValueKind.Number &&
                ssrc.TryGetInt32(out var value) &&
                value > 0)
            {
                return value;
            }
        }
        catch (JsonException)
        {
            if (throwOnInvalid)
            {
                RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            }
        }

        return null;
    }

    private static void AddSourcesFromParams(string? paramsJson, ISet<int> sources, bool throwOnInvalid)
    {
        if (string.IsNullOrWhiteSpace(paramsJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(paramsJson);
            AddPositiveIntProperty(document.RootElement, "ssrc", sources);
            if (!document.RootElement.TryGetProperty("ssrc-groups", out var groups) ||
                groups.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var group in groups.EnumerateArray())
            {
                if (!group.TryGetProperty("sources", out var groupSources) ||
                    groupSources.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var source in groupSources.EnumerateArray())
                {
                    AddPositiveInt(source, sources);
                }
            }
        }
        catch (JsonException)
        {
            if (throwOnInvalid)
            {
                RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            }
        }
    }

    private static void AddPositiveIntProperty(JsonElement element, string propertyName, ISet<int> values)
    {
        if (element.TryGetProperty(propertyName, out var value))
        {
            AddPositiveInt(value, values);
        }
    }

    private static void AddPositiveInt(JsonElement element, ISet<int> values)
    {
        if (element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out var value) &&
            value > 0)
        {
            values.Add(value);
        }
    }

    public static IPeer ToPeer(PeerType peerType, long peerId)
    {
        return peerType switch
        {
            PeerType.Chat => new TPeerChat { ChatId = peerId },
            PeerType.Channel => new TPeerChannel { ChannelId = peerId },
            _ => new TPeerUser { UserId = peerId }
        };
    }
}
