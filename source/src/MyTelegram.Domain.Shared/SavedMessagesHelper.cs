namespace MyTelegram;

/// <summary>
/// Canonical rules for Saved Messages (<c>inputPeerSelf</c>), saved subdialog resolution, and
/// forward header shaping shared across Domain, Converters, QueryHandlers, and Messenger.
/// See https://corefork.telegram.org/api/saved-messages
/// </summary>
public static class SavedMessagesHelper
{
    public sealed record ForwardShapingResult(
        MessageFwdHeader? FwdHeader,
        Peer? SavedPeerId,
        Peer? SendAs,
        bool IsOut,
        long? PostChannelId,
        int? PostMessageId);

    public static bool IsSavedMessagesPeer(Peer? peer, long selfUserId)
    {
        return peer != null &&
               (peer.PeerType == PeerType.Self ||
                (peer.PeerType == PeerType.User && peer.PeerId == selfUserId));
    }

    /// <summary>
    /// Regular (non-service, non-quick-reply) messages that belong to a user's Saved Messages chat
    /// and participate in saved subdialogs.
    /// </summary>
    public static bool IsSavedMessagesMessage(
        long ownerPeerId,
        PeerType toPeerType,
        long toPeerId,
        bool isQuickReplyMessage,
        SendMessageType sendMessageType)
    {
        return !isQuickReplyMessage &&
               sendMessageType != SendMessageType.MessageService &&
               ownerPeerId == toPeerId &&
               toPeerType is PeerType.Self or PeerType.User;
    }

    /// <summary>
    /// Any non-quick-reply message inside a user's Saved Messages chat (used for
    /// <c>reactions_as_tags</c>).
    /// </summary>
    public static bool IsSavedMessagesChatMessage(
        long ownerPeerId,
        PeerType toPeerType,
        long toPeerId,
        bool isQuickReplyMessage)
    {
        return !isQuickReplyMessage &&
               ownerPeerId == toPeerId &&
               toPeerType is PeerType.Self or PeerType.User;
    }

    /// <summary>
    /// Normalizes a saved peer so <see cref="PeerType.Self"/> and <c>Peer(User, selfUserId)</c>
    /// always map to the same canonical key <c>Peer(User, selfUserId)</c>.
    /// </summary>
    public static Peer NormalizeSavedPeer(Peer peer, long selfUserId)
    {
        if (peer.PeerType == PeerType.Self || (peer.PeerType == PeerType.User && peer.PeerId == selfUserId))
        {
            return new Peer(PeerType.User, selfUserId);
        }

        return peer;
    }

    public static bool SavedPeersEqual(Peer? a, Peer? b, long selfUserId)
    {
        if (a == null || b == null)
        {
            return a == null && b == null;
        }

        var na = NormalizeSavedPeer(a, selfUserId);
        var nb = NormalizeSavedPeer(b, selfUserId);
        return na.PeerType == nb.PeerType && na.PeerId == nb.PeerId;
    }

    /// <summary>
    /// Resolves the effective saved subdialog peer for a Saved Message, supporting both modern
    /// records with <paramref name="savedPeerId"/> and legacy records where it is null.
    /// Matches https://corefork.telegram.org/api/saved-messages#subdialogs and TDLib
    /// <c>SavedMessagesTopicId</c>.
    /// </summary>
    public static Peer ResolveEffectiveSavedPeer(long selfUserId, Peer? savedPeerId, MessageFwdHeader? fwdHeader)
    {
        if (savedPeerId != null && savedPeerId.PeerType != PeerType.Empty && savedPeerId.PeerType != PeerType.Unknown)
        {
            return NormalizeSavedPeer(savedPeerId, selfUserId);
        }

        if (fwdHeader != null)
        {
            if (fwdHeader.SavedFromPeer != null &&
                fwdHeader.SavedFromPeer.PeerType != PeerType.Empty &&
                fwdHeader.SavedFromPeer.PeerType != PeerType.Unknown)
            {
                return NormalizeSavedPeer(fwdHeader.SavedFromPeer, selfUserId);
            }

            if (!string.IsNullOrEmpty(fwdHeader.SavedFromName))
            {
                return new Peer(PeerType.User, MyTelegramConsts.AnonymousUserId);
            }

            if (fwdHeader.FromId != null &&
                fwdHeader.FromId.PeerType != PeerType.Empty &&
                fwdHeader.FromId.PeerType != PeerType.Unknown)
            {
                return new Peer(PeerType.User, selfUserId);
            }

            if (!string.IsNullOrEmpty(fwdHeader.FromName))
            {
                return new Peer(PeerType.User, MyTelegramConsts.AnonymousUserId);
            }
        }

        return new Peer(PeerType.User, selfUserId);
    }

    /// <summary>
    /// Computes the forward header and <c>saved_peer_id</c> for both immediate forwards
    /// (<c>ForwardMessageSaga</c>) and scheduled forwards (<c>ForwardMessagesHandler</c>).
    /// </summary>
    public static ForwardShapingResult BuildForwardHeaderAndSavedPeer(
        long selfUserId,
        Peer fromPeer,
        Peer toPeer,
        Peer originalToPeer,
        Peer originalSenderPeer,
        long originalSenderUserId,
        int originalMessageId,
        int originalDate,
        bool originalPost,
        string? originalPostAuthor,
        Peer? originalSendAs,
        MessageFwdHeader? originalFwdHeader,
        bool forwardFromLinkedChannel,
        bool dropAuthor,
        Peer? requestedSendAs,
        IReadOnlyDictionary<long, string>? hiddenAuthorNames)
    {
        if (forwardFromLinkedChannel)
        {
            var linkedFwd = new MessageFwdHeader
            {
                Imported = false,
                SavedOut = false,
                Date = originalDate,
                ChannelPost = originalMessageId,
                PostAuthor = originalPostAuthor,
                SavedFromPeer = originalToPeer,
                SavedFromMsgId = originalMessageId,
                FromId = originalToPeer,
                ForwardFromLinkedChannel = true
            };

            return new ForwardShapingResult(
                linkedFwd,
                fromPeer,
                requestedSendAs,
                false,
                originalToPeer.PeerId,
                originalMessageId);
        }

        var isToSavedMessages = IsSavedMessagesPeer(toPeer, selfUserId);

        if (dropAuthor)
        {
            return new ForwardShapingResult(
                null,
                isToSavedMessages ? new Peer(PeerType.User, selfUserId) : null,
                isToSavedMessages ? null : requestedSendAs,
                true,
                null,
                null);
        }

        // 1. Determine original origin (FromId / FromName / Date / ChannelPost / PostAuthor).
        var isImported = originalFwdHeader is { Imported: true };
        Peer? origFromId = null;
        string? origFromName = null;
        int origDate;
        int? origChannelPost = null;
        string? origPostAuthor = null;

        if (isImported)
        {
            origFromName = originalFwdHeader!.FromName;
            origDate = originalFwdHeader.Date;
        }
        else if (originalFwdHeader != null)
        {
            origDate = originalFwdHeader.Date;
            origChannelPost = originalFwdHeader.ChannelPost;
            origPostAuthor = originalFwdHeader.PostAuthor;

            if (originalFwdHeader.FromId != null)
            {
                if (originalFwdHeader.FromId.PeerType == PeerType.User &&
                    originalFwdHeader.FromId.PeerId != selfUserId &&
                    hiddenAuthorNames != null &&
                    hiddenAuthorNames.TryGetValue(originalFwdHeader.FromId.PeerId, out var hiddenOrigName) &&
                    !string.IsNullOrEmpty(hiddenOrigName))
                {
                    origFromName = hiddenOrigName;
                }
                else
                {
                    origFromId = NormalizeSavedPeer(originalFwdHeader.FromId, selfUserId);
                }
            }
            else
            {
                origFromName = originalFwdHeader.FromName;
            }
        }
        else
        {
            origDate = originalDate;
            if (originalToPeer.PeerType == PeerType.Channel && (originalPost || originalSendAs != null))
            {
                origFromId = originalPost ? originalToPeer : (originalSendAs ?? originalToPeer);
                origChannelPost = originalPost ? originalMessageId : null;
                origPostAuthor = originalPostAuthor;
            }
            else
            {
                if (originalSenderUserId != selfUserId &&
                    hiddenAuthorNames != null &&
                    hiddenAuthorNames.TryGetValue(originalSenderUserId, out var hiddenName) &&
                    !string.IsNullOrEmpty(hiddenName))
                {
                    origFromName = hiddenName;
                }
                else
                {
                    origFromId = NormalizeSavedPeer(originalSenderPeer, selfUserId);
                }
            }
        }

        var fwd = new MessageFwdHeader
        {
            Imported = false,
            SavedOut = false,
            FromId = origFromId,
            FromName = origFromName,
            ChannelPost = origChannelPost,
            PostAuthor = origPostAuthor,
            Date = origDate,
            PsaType = null,
            ForwardFromLinkedChannel = false
        };

        if (isImported)
        {
            fwd.SavedFromId = NormalizeSavedPeer(originalSenderPeer, selfUserId);
        }

        if (!isToSavedMessages)
        {
            return new ForwardShapingResult(fwd, null, requestedSendAs, true, null, null);
        }

        // 2. Populate Saved Messages subdialog fields (saved_from_* + saved_peer_id).
        var normalizedFromPeer = NormalizeSavedPeer(fromPeer, selfUserId);
        var isOriginalOut = !originalPost && originalSenderUserId == selfUserId;
        string? immediateHiddenName = null;
        var immediateSenderHidden = !isImported &&
                                    !isOriginalOut &&
                                    hiddenAuthorNames != null &&
                                    hiddenAuthorNames.TryGetValue(originalSenderUserId, out immediateHiddenName) &&
                                    !string.IsNullOrEmpty(immediateHiddenName);

        fwd.SavedOut = isOriginalOut;
        fwd.SavedFromMsgId = originalMessageId;
        fwd.SavedDate = originalDate;

        Peer savedPeerId;
        if (IsSavedMessagesPeer(fromPeer, selfUserId))
        {
            var selfPeer = new Peer(PeerType.User, selfUserId);
            fwd.SavedFromPeer = selfPeer;
            fwd.SavedFromId = selfPeer;
            savedPeerId = selfPeer;
        }
        else if (fromPeer.PeerType is PeerType.Channel or PeerType.Chat)
        {
            fwd.SavedFromPeer = normalizedFromPeer;
            if (immediateSenderHidden)
            {
                fwd.SavedFromId = null;
                fwd.SavedFromName = immediateHiddenName;
            }
            else
            {
                fwd.SavedFromId = originalPost
                    ? normalizedFromPeer
                    : NormalizeSavedPeer(originalSendAs ?? originalSenderPeer, selfUserId);
            }

            savedPeerId = normalizedFromPeer;
        }
        else
        {
            // Private chat with another user.
            if (immediateSenderHidden)
            {
                fwd.SavedFromPeer = null;
                fwd.SavedFromId = null;
                fwd.SavedFromName = immediateHiddenName;
                savedPeerId = new Peer(PeerType.User, MyTelegramConsts.AnonymousUserId);
            }
            else
            {
                fwd.SavedFromPeer = normalizedFromPeer;
                fwd.SavedFromId = NormalizeSavedPeer(originalSenderPeer, selfUserId);
                savedPeerId = normalizedFromPeer;
            }
        }

        return new ForwardShapingResult(fwd, savedPeerId, null, true, null, null);
    }
}
