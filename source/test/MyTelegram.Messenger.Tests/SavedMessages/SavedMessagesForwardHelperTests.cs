using Shouldly;

namespace MyTelegram.Messenger.Tests.SavedMessages;

public class SavedMessagesForwardHelperTests
{
    private const long SelfId = 2010001;
    private const long FriendId = 2010002;
    private const long HiddenUserId = 2010003;
    private const long ThirdUserId = 2010004;
    private const long ChannelId = 800000000042;
    private const long GroupId = 800000000099;

    [Fact]
    public void ResolveEffectiveSavedPeer_handles_explicit_and_legacy_fallback_rules()
    {
        // Explicit Self normalizes to User(self)
        SavedMessagesHelper.ResolveEffectiveSavedPeer(SelfId, new Peer(PeerType.Self, SelfId), null)
            .ShouldBe(new Peer(PeerType.User, SelfId));

        // Legacy null with no fwd header => My Notes (User(self))
        SavedMessagesHelper.ResolveEffectiveSavedPeer(SelfId, null, null)
            .ShouldBe(new Peer(PeerType.User, SelfId));

        // Legacy null with SavedFromPeer => SavedFromPeer
        SavedMessagesHelper.ResolveEffectiveSavedPeer(SelfId, null, new MessageFwdHeader
        {
            SavedFromPeer = new Peer(PeerType.Channel, ChannelId)
        }).ShouldBe(new Peer(PeerType.Channel, ChannelId));

        // Legacy null with SavedFromName only => AnonymousUserId (2666000)
        SavedMessagesHelper.ResolveEffectiveSavedPeer(SelfId, null, new MessageFwdHeader
        {
            SavedFromName = "Hidden Person"
        }).ShouldBe(new Peer(PeerType.User, MyTelegramConsts.AnonymousUserId));

        // Legacy null with FromId only (no SavedFromPeer) => My Notes
        SavedMessagesHelper.ResolveEffectiveSavedPeer(SelfId, null, new MessageFwdHeader
        {
            FromId = new Peer(PeerType.User, FriendId)
        }).ShouldBe(new Peer(PeerType.User, SelfId));

        // Legacy null with FromName only => AnonymousUserId (2666000)
        SavedMessagesHelper.ResolveEffectiveSavedPeer(SelfId, null, new MessageFwdHeader
        {
            FromName = "Hidden Author"
        }).ShouldBe(new Peer(PeerType.User, MyTelegramConsts.AnonymousUserId));
    }

    [Fact]
    public void Forwarding_incoming_PM_from_hidden_user_to_SavedMessages_uses_AnonymousUserId_2666000()
    {
        var result = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: SelfId,
            fromPeer: new Peer(PeerType.User, HiddenUserId),
            toPeer: new Peer(PeerType.Self, SelfId),
            originalToPeer: new Peer(PeerType.User, HiddenUserId),
            originalSenderPeer: new Peer(PeerType.User, HiddenUserId),
            originalSenderUserId: HiddenUserId,
            originalMessageId: 123,
            originalDate: 1700000000,
            originalPost: false,
            originalPostAuthor: null,
            originalSendAs: null,
            originalFwdHeader: null,
            forwardFromLinkedChannel: false,
            dropAuthor: false,
            requestedSendAs: null,
            hiddenAuthorNames: new Dictionary<long, string> { [HiddenUserId] = "Secret Alice" });

        result.SavedPeerId.ShouldBe(new Peer(PeerType.User, MyTelegramConsts.AnonymousUserId));
        result.SendAs.ShouldBeNull();
        result.FwdHeader.ShouldNotBeNull();
        result.FwdHeader!.FromId.ShouldBeNull();
        result.FwdHeader.FromName.ShouldBe("Secret Alice");
        result.FwdHeader.SavedFromPeer.ShouldBeNull();
        result.FwdHeader.SavedFromName.ShouldBe("Secret Alice");
        result.FwdHeader.SavedFromMsgId.ShouldBe(123);
        result.FwdHeader.SavedDate.ShouldBe(1700000000);
        result.FwdHeader.SavedOut.ShouldBeFalse();
    }

    [Fact]
    public void Forwarding_incoming_PM_from_hidden_user_to_regular_chat_never_leaks_SavedPeerId()
    {
        var result = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: SelfId,
            fromPeer: new Peer(PeerType.User, HiddenUserId),
            toPeer: new Peer(PeerType.User, ThirdUserId),
            originalToPeer: new Peer(PeerType.User, HiddenUserId),
            originalSenderPeer: new Peer(PeerType.User, HiddenUserId),
            originalSenderUserId: HiddenUserId,
            originalMessageId: 123,
            originalDate: 1700000000,
            originalPost: false,
            originalPostAuthor: null,
            originalSendAs: null,
            originalFwdHeader: null,
            forwardFromLinkedChannel: false,
            dropAuthor: false,
            requestedSendAs: null,
            hiddenAuthorNames: new Dictionary<long, string> { [HiddenUserId] = "Secret Alice" });

        result.SavedPeerId.ShouldBeNull();
        result.FwdHeader.ShouldNotBeNull();
        result.FwdHeader!.FromId.ShouldBeNull();
        result.FwdHeader.FromName.ShouldBe("Secret Alice");
        result.FwdHeader.SavedFromPeer.ShouldBeNull();
    }

    [Fact]
    public void Forwarding_group_message_from_hidden_user_to_SavedMessages_keeps_group_as_SavedPeerId()
    {
        var groupPeer = new Peer(PeerType.Channel, GroupId);
        var result = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: SelfId,
            fromPeer: groupPeer,
            toPeer: new Peer(PeerType.Self, SelfId),
            originalToPeer: groupPeer,
            originalSenderPeer: new Peer(PeerType.User, HiddenUserId),
            originalSenderUserId: HiddenUserId,
            originalMessageId: 77,
            originalDate: 1700000100,
            originalPost: false,
            originalPostAuthor: null,
            originalSendAs: null,
            originalFwdHeader: null,
            forwardFromLinkedChannel: false,
            dropAuthor: false,
            requestedSendAs: null,
            hiddenAuthorNames: new Dictionary<long, string> { [HiddenUserId] = "Secret Alice" });

        result.SavedPeerId.ShouldBe(groupPeer);
        result.FwdHeader.ShouldNotBeNull();
        result.FwdHeader!.FromId.ShouldBeNull();
        result.FwdHeader.FromName.ShouldBe("Secret Alice");
        result.FwdHeader.SavedFromPeer.ShouldBe(groupPeer);
        result.FwdHeader.SavedFromName.ShouldBe("Secret Alice");
    }

    [Fact]
    public void Forwarding_to_SavedMessages_with_DropAuthor_routes_to_MyNotes()
    {
        var result = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: SelfId,
            fromPeer: new Peer(PeerType.User, FriendId),
            toPeer: new Peer(PeerType.Self, SelfId),
            originalToPeer: new Peer(PeerType.User, FriendId),
            originalSenderPeer: new Peer(PeerType.User, FriendId),
            originalSenderUserId: FriendId,
            originalMessageId: 55,
            originalDate: 1700000200,
            originalPost: false,
            originalPostAuthor: null,
            originalSendAs: null,
            originalFwdHeader: null,
            forwardFromLinkedChannel: false,
            dropAuthor: true,
            requestedSendAs: null,
            hiddenAuthorNames: null);

        result.FwdHeader.ShouldBeNull();
        result.SavedPeerId.ShouldBe(new Peer(PeerType.User, SelfId));
    }

    [Fact]
    public void Forwarding_own_outgoing_PM_to_SavedMessages_sets_SavedOut_and_keeps_chat_peer()
    {
        var friendPeer = new Peer(PeerType.User, FriendId);
        var result = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: SelfId,
            fromPeer: friendPeer,
            toPeer: new Peer(PeerType.Self, SelfId),
            originalToPeer: friendPeer,
            originalSenderPeer: new Peer(PeerType.User, SelfId),
            originalSenderUserId: SelfId,
            originalMessageId: 99,
            originalDate: 1700000300,
            originalPost: false,
            originalPostAuthor: null,
            originalSendAs: null,
            originalFwdHeader: null,
            forwardFromLinkedChannel: false,
            dropAuthor: false,
            requestedSendAs: null,
            hiddenAuthorNames: new Dictionary<long, string> { [FriendId] = "Hidden Friend" });

        result.SavedPeerId.ShouldBe(friendPeer);
        result.FwdHeader.ShouldNotBeNull();
        result.FwdHeader!.SavedOut.ShouldBeTrue();
        result.FwdHeader.FromId.ShouldBe(new Peer(PeerType.User, SelfId));
        result.FwdHeader.SavedFromPeer.ShouldBe(friendPeer);
    }

    [Fact]
    public void Reforwarding_channel_post_from_friend_chat_to_SavedMessages_preserves_original_channel_origin()
    {
        var channelPeer = new Peer(PeerType.Channel, ChannelId);
        var friendPeer = new Peer(PeerType.User, FriendId);
        var originalFwd = new MessageFwdHeader
        {
            FromId = channelPeer,
            ChannelPost = 42,
            PostAuthor = "Editor",
            Date = 1690000000
        };

        var result = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: SelfId,
            fromPeer: friendPeer,
            toPeer: new Peer(PeerType.Self, SelfId),
            originalToPeer: friendPeer,
            originalSenderPeer: friendPeer,
            originalSenderUserId: FriendId,
            originalMessageId: 500,
            originalDate: 1700000500,
            originalPost: false,
            originalPostAuthor: null,
            originalSendAs: null,
            originalFwdHeader: originalFwd,
            forwardFromLinkedChannel: false,
            dropAuthor: false,
            requestedSendAs: null,
            hiddenAuthorNames: null);

        result.SavedPeerId.ShouldBe(friendPeer);
        result.FwdHeader.ShouldNotBeNull();
        result.FwdHeader!.FromId.ShouldBe(channelPeer);
        result.FwdHeader.ChannelPost.ShouldBe(42);
        result.FwdHeader.PostAuthor.ShouldBe("Editor");
        result.FwdHeader.Date.ShouldBe(1690000000);
        result.FwdHeader.SavedFromPeer.ShouldBe(friendPeer);
        result.FwdHeader.SavedFromMsgId.ShouldBe(500);
        result.FwdHeader.SavedDate.ShouldBe(1700000500);
    }

    [Fact]
    public void Forwarding_own_broadcast_channel_post_sets_SavedOut_false()
    {
        var channelPeer = new Peer(PeerType.Channel, ChannelId);
        var result = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: SelfId,
            fromPeer: channelPeer,
            toPeer: new Peer(PeerType.Self, SelfId),
            originalToPeer: channelPeer,
            originalSenderPeer: new Peer(PeerType.User, SelfId),
            originalSenderUserId: SelfId,
            originalMessageId: 12,
            originalDate: 1700000600,
            originalPost: true,
            originalPostAuthor: "Admin",
            originalSendAs: null,
            originalFwdHeader: null,
            forwardFromLinkedChannel: false,
            dropAuthor: false,
            requestedSendAs: null,
            hiddenAuthorNames: null);

        result.SavedPeerId.ShouldBe(channelPeer);
        result.FwdHeader.ShouldNotBeNull();
        result.FwdHeader!.SavedOut.ShouldBeFalse();
        result.FwdHeader.FromId.ShouldBe(channelPeer);
        result.FwdHeader.ChannelPost.ShouldBe(12);
        result.FwdHeader.PostAuthor.ShouldBe("Admin");
    }
}
