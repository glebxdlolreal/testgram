using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Schema;
using Shouldly;

namespace MyTelegram.Messenger.Tests.SavedMessages;

public class SavedDialogsServiceTests
{
    private const long SelfId = 2010001;
    private const long UserA = 2010002;
    private const long UserB = 2010003;
    private const long ChannelC = 800000000101;

    [Fact]
    public void ComputeSavedDialogsHash_matches_Android_SavedMessagesController_calcHash()
    {
        var dialogs = new List<SavedDialogSummary>
        {
            new(new Peer(PeerType.User, SelfId), Pinned: true, TopMessageId: 50, Date: 1700000500, EditDate: 1700000900),
            new(new Peer(PeerType.Channel, ChannelC), Pinned: false, TopMessageId: 40, Date: 1700000400, EditDate: null)
        };

        var actual = SavedDialogAppService.ComputeSavedDialogsHashStatic(dialogs);

        ulong acc = 0;
        acc = VectorHashHelper.Mix(acc, 1L);
        acc = VectorHashHelper.Mix(acc, SelfId);
        acc = VectorHashHelper.Mix(acc, 50L);
        acc = VectorHashHelper.Mix(acc, 1700000900L);

        acc = VectorHashHelper.Mix(acc, 0L);
        acc = VectorHashHelper.Mix(acc, ChannelC);
        acc = VectorHashHelper.Mix(acc, 40L);
        acc = VectorHashHelper.Mix(acc, 1700000400L);

        actual.ShouldBe((long)acc);
    }

    [Fact]
    public void SliceHistory_supports_standard_negative_addOffset_TDLib_date_and_Android_sentinel()
    {
        var peer = new Peer(PeerType.User, SelfId);
        var entriesDesc = new List<SavedDialogAppService.SavedMessageEntry>
        {
            new(100, 1000, null, PeerType.Self, SelfId, peer, false),
            new(90, 900, null, PeerType.Self, SelfId, peer, false),
            new(80, 800, null, PeerType.Self, SelfId, peer, false),
            new(70, 700, null, PeerType.Self, SelfId, peer, false),
            new(60, 600, null, PeerType.Self, SelfId, peer, false)
        };

        // Standard first page
        SavedDialogAppService.SliceHistory(entriesDesc, 0, 0, 0, 2, 0, 0, out var hasMore1)
            .ShouldBe([100, 90]);
        hasMore1.ShouldBeTrue();

        // Paginate by offset_id
        SavedDialogAppService.SliceHistory(entriesDesc, 90, 0, 0, 2, 0, 0, out var hasMore2)
            .ShouldBe([80, 70]);
        hasMore2.ShouldBeTrue();

        // Negative add_offset centered around message 80
        SavedDialogAppService.SliceHistory(entriesDesc, 80, 0, -2, 3, 0, 0, out _)
            .ShouldBe([90, 80, 70]);

        // TDLib GetSavedMessageByDateQuery: offset_id=0, offset_date=800, add_offset=-2, limit=4
        SavedDialogAppService.SliceHistory(entriesDesc, 0, 800, -2, 4, 0, 0, out _)
            .ShouldBe([100, 90, 80, 70]);

        // Android hasSavedMessages: offset_id=INT_MAX, offset_date=INT_MAX, add_offset=-1, limit=1
        SavedDialogAppService.SliceHistory(entriesDesc, int.MaxValue, int.MaxValue, -1, 1, 0, 0, out _)
            .ShouldBe([100]);

        // min_id and max_id bounds
        SavedDialogAppService.SliceHistory(entriesDesc, 0, 0, 0, 10, maxId: 95, minId: 65, out var hasMoreBounds)
            .ShouldBe([90, 80, 70]);
        hasMoreBounds.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task SavedDialogAppService_handles_legacy_messages_pins_limits_reordering_and_delete_batch()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var col = mongo.Database.GetCollection<BsonDocument>("eventflow-messagereadmodel");

        await col.InsertManyAsync([
            // Legacy direct message (SavedPeerId == null) -> My Notes (User(SelfId))
            SavedMsgDoc(10, date: 1000, savedPeer: null),
            // Forwarded from UserA
            SavedMsgDoc(20, date: 2000, savedPeer: new Peer(PeerType.User, UserA), hasReactions: true),
            // Forwarded from ChannelC
            SavedMsgDoc(30, date: 3000, savedPeer: new Peer(PeerType.Channel, ChannelC)),
            // Forwarded from UserB
            SavedMsgDoc(40, date: 4000, savedPeer: new Peer(PeerType.User, UserB)),
            // Quick reply & service message MUST be excluded
            new BsonDocument
            {
                { "_id", "qr-1" }, { "OwnerPeerId", SelfId }, { "ToPeerId", SelfId },
                { "ToPeerType", (int)PeerType.Self }, { "MessageId", 99 }, { "Date", 9999 },
                { "SendMessageType", (int)SendMessageType.Text }, { "IsQuickReplyMessage", true },
                { "SavedPeerId", BsonNull.Value }
            },
            new BsonDocument
            {
                { "_id", "svc-1" }, { "OwnerPeerId", SelfId }, { "ToPeerId", SelfId },
                { "ToPeerType", (int)PeerType.User }, { "MessageId", 98 }, { "Date", 9998 },
                { "SendMessageType", (int)SendMessageType.MessageService }, { "IsQuickReplyMessage", false },
                { "SavedPeerId", BsonNull.Value }
            }
        ]);

        var service = new SavedDialogAppService(mongo.Database);

        // Initial page without pins: sorted by Date DESC (UserB, ChannelC, UserA, Self)
        var initial = await service.GetSavedDialogsPageAsync(SelfId, false, 0, 0, null, 10);
        initial.TotalCount.ShouldBe(4);
        initial.HasMore.ShouldBeFalse();
        initial.Dialogs.Select(d => d.Peer.PeerId).ShouldBe([UserB, ChannelC, UserA, SelfId]);

        // Pin Self and UserA; pinning third with limit 2 must throw PINNED_DIALOGS_TOO_MUCH
        await service.SetPinnedPeerAsync(SelfId, new Peer(PeerType.Self, SelfId), true, maxPinnedLimit: 2);
        await service.SetPinnedPeerAsync(SelfId, new Peer(PeerType.User, UserA), true, maxPinnedLimit: 2);
        var ex = await Should.ThrowAsync<RpcException>(() =>
            service.SetPinnedPeerAsync(SelfId, new Peer(PeerType.User, UserB), true, maxPinnedLimit: 2));
        ex.RpcError.Message.ShouldBe("PINNED_DIALOGS_TOO_MUCH");

        // Pinned appear first in pinned order (UserA inserted most recently at index 0, then Self)
        var withPins = await service.GetSavedDialogsPageAsync(SelfId, false, 0, 0, null, 10);
        withPins.Dialogs.Select(d => (d.Peer.PeerId, d.Pinned))
            .ShouldBe([(UserA, true), (SelfId, true), (UserB, false), (ChannelC, false)]);

        // TDLib initial call: exclude_pinned=true, offset_date=INT_MAX
        var tdlibPage = await service.GetSavedDialogsPageAsync(SelfId, true, int.MaxValue, 0, null, 1);
        tdlibPage.TotalCount.ShouldBe(2);
        tdlibPage.HasMore.ShouldBeTrue();
        tdlibPage.Dialogs.Select(d => d.Peer.PeerId).ShouldBe([UserB]);

        // Reorder pinned (force=false swaps Self before UserA)
        var reordered = await service.ReorderPinnedPeersAsync(
            SelfId, [new Peer(PeerType.User, SelfId)], force: false, maxPinnedLimit: 5);
        reordered.Select(p => p.PeerId).ShouldBe([SelfId, UserA]);

        // Reorder pinned (force=true replaces set with just ChannelC)
        var forced = await service.ReorderPinnedPeersAsync(
            SelfId, [new Peer(PeerType.Channel, ChannelC)], force: true, maxPinnedLimit: 5);
        forced.Select(p => p.PeerId).ShouldBe([ChannelC]);

        // Delete batch for UserA computes newTopMessageId=40 and detects HasReactionTags=true
        var deleteBatch = await service.GetSavedMessagesForDeleteAsync(SelfId, new Peer(PeerType.User, UserA), 0, 0, 0, 500);
        deleteBatch.Items.Select(i => i.MessageId).ShouldBe([20]);
        deleteBatch.HasMore.ShouldBeFalse();
        deleteBatch.NewTopMessageId.ShouldBe(40);
        deleteBatch.HasReactionTags.ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task SavedReactionTagAppService_aggregates_authoritative_counts_global_vs_per_peer()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var col = mongo.Database.GetCollection<BsonDocument>("eventflow-messagereadmodel");

        await col.InsertManyAsync([
            SavedMsgDoc(1, 1000, new Peer(PeerType.User, SelfId), reactions: ["❤️", "🔥"]),
            SavedMsgDoc(2, 2000, new Peer(PeerType.User, UserA), reactions: ["❤"])
        ]);

        var tagService = new SavedReactionTagAppService(mongo.Database);
        await tagService.SetTitleAsync(SelfId, new TReactionEmoji { Emoticon = "❤" }, "Favorites");
        await tagService.SetTitleAsync(SelfId, new TReactionEmoji { Emoticon = "👍" }, "Unused");

        // Global list: merges ❤️ and ❤ (count 2, title Favorites), includes 🔥 (count 1), includes 👍 (count 0 with title Unused)
        var globalTags = await tagService.GetTagsAsync(SelfId, savedPeer: null);
        globalTags.Count.ShouldBe(3);
        globalTags[0].Count.ShouldBe(2);
        globalTags[0].Title.ShouldBe("Favorites");
        globalTags[1].Count.ShouldBe(1);
        globalTags[1].Title.ShouldBeNull();
        globalTags[2].Count.ShouldBe(0);
        globalTags[2].Title.ShouldBe("Unused");

        // Per-peer list (UserA): ONLY count > 0 in UserA, Title MUST be null
        var peerTags = await tagService.GetTagsAsync(SelfId, new Peer(PeerType.User, UserA));
        peerTags.Count.ShouldBe(1);
        peerTags[0].Count.ShouldBe(1);
        peerTags[0].Title.ShouldBeNull();

        // Clearing Unused's title drops it from global list since count == 0
        await tagService.SetTitleAsync(SelfId, new TReactionEmoji { Emoticon = "👍" }, null);
        var afterClear = await tagService.GetTagsAsync(SelfId, savedPeer: null);
        afterClear.Count.ShouldBe(2);
    }

    [RequiresMongoDbFact]
    public async Task UnpinAll_saved_peer_predicate_matches_legacy_MyNotes_without_touching_other_subdialogs()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var messages = mongo.Database.GetCollection<MessageReadModel>("eventflow-messagereadmodel");
        var docs = mongo.Database.GetCollection<BsonDocument>("eventflow-messagereadmodel");

        await docs.InsertManyAsync([
            SavedMsgDoc(10, 1000, savedPeer: null, pinned: true),
            SavedMsgDoc(11, 1100, savedPeer: new Peer(PeerType.User, SelfId), pinned: true),
            SavedMsgDoc(12, 1200, savedPeer: new Peer(PeerType.User, UserA), pinned: true)
        ]);

        var predicate = GetSimpleMessageListQueryHandler.BuildPredicate(new GetSimpleMessageListQuery(
            SelfId,
            new Peer(PeerType.Self, SelfId),
            MessageIds: null,
            Pinned: true,
            IncludeOtherParticipantMessages: false,
            Limit: 500,
            SavedPeerId: new Peer(PeerType.User, SelfId)));

        var matched = await messages.Find(predicate).Project(m => m.MessageId).ToListAsync();
        matched.OrderBy(id => id).ShouldBe([10, 11]);
    }

    private static BsonDocument SavedMsgDoc(
        int messageId,
        int date,
        Peer? savedPeer,
        bool pinned = false,
        bool hasReactions = false,
        string[]? reactions = null)
    {
        var rxArray = new BsonArray();
        if (reactions != null)
        {
            foreach (var emo in reactions)
            {
                rxArray.Add(new BsonDocument
                {
                    { "Emoticon", emo },
                    { "CustomEmojiDocumentId", BsonNull.Value },
                    { "Count", 1 }
                });
            }
        }
        else if (hasReactions)
        {
            rxArray.Add(new BsonDocument
            {
                { "Emoticon", "❤" },
                { "CustomEmojiDocumentId", BsonNull.Value },
                { "Count", 1 }
            });
        }

        return new BsonDocument
        {
            { "_id", $"msg-{SelfId}-{messageId}" },
            { "OwnerPeerId", SelfId },
            { "ToPeerId", SelfId },
            { "ToPeerType", (int)PeerType.Self },
            { "MessageId", messageId },
            { "Date", date },
            { "EditDate", BsonNull.Value },
            { "Pinned", pinned },
            { "SendMessageType", (int)SendMessageType.Text },
            { "IsQuickReplyMessage", false },
            { "SavedPeerId", savedPeer == null ? BsonNull.Value : new BsonDocument { { "PeerType", (int)savedPeer.PeerType }, { "PeerId", savedPeer.PeerId } } },
            { "FwdHeader", BsonNull.Value },
            { "Reactions", rxArray }
        };
    }
}
