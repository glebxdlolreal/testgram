using System.Reflection;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Domain.Shared;
using MyTelegram.EventFlow.ReadStores;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Search;

public class MessageSearchOperatorTests
{
    [Theory]
    [InlineData("@ слово")]
    [InlineData("@person")]
    [InlineData("#more")]
    [InlineData("quote me")]
    [InlineData("'word'")]
    [InlineData("\"two words\"")]
    [InlineData("\"a.*\"")]
    [InlineData("ordinary")]
    public void Mixed_queries_remain_text(string q)
    {
        MessageSearch.Parse(q, true).ShouldBe(new MessageSearch(MessageSearchMode.Text, q));
    }

    [RequiresMongoDbFact]
    public async Task Operators_filter_before_paging_and_count_the_whole_scope()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var encryption = new Mock<IMessageEncryptionHelper>();
        encryption.Setup(x => x.Decrypt(1, 4, It.IsAny<ReadOnlyMemory<byte>>())).Returns("слово!");
        var store = Mock.Of<IQueryOnlyReadModelStore<MessageReadModel>>();
        var tokens = Mock.Of<IQueryOnlyReadModelStore<MessageTokenReadModel>>();
        var pages = new GetMessagesQueryHandler(store, tokens, db, encryption.Object);
        var counts = new GetMessagesCountQueryHandler(store, tokens, db, encryption.Object);
        static BsonDocument Row(int id, long sender, string text, int reply = 0, long peer = 2, long owner = 1) => new()
        {
            { "_id", $"{owner}-{id}" }, { "MessageId", id }, { "OwnerPeerId", owner }, { "Date", id },
            { "ToPeerId", peer }, { "ToPeerType", (int)(owner == 1 ? PeerType.User : PeerType.Channel) },
            { "SenderUserId", sender }, { "Message", text }, { "ReplyToMsgId", reply }, { "IsQuickReplyMessage", false }
        };
        await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertManyAsync([
            Row(1, 1, "(Слово),"), Row(2, 2, "словоизменение", 1).Add("MentionedUserIds", new BsonArray { 1L }),
            Row(3, 2, "a\"b", 2), Row(4, 2, "").Add("EncryptedData", new byte[] { 1 }),
            Row(5, 2, "_слово", 1), Row(6, 3, "слово", 1, 3), Row(1, 3, "", 0, 7, 7),
            Row(8, 3, "\"", 1, 7, 7).Add("MentionedUserIds", new BsonArray { 1L }),
            Row(9, 3, "\"", 1, 9, 9).Add("MentionedUserIds", new BsonArray { 1L })
        ]);

        async Task Check(string q, int[] expected, int total, int offset = 0, bool global = false, bool community = false)
        {
            var search = MessageSearch.Parse(q, !global);
            var window = new OffsetHelper().GetOffsetInfo(0, global ? 0 : offset, expected.Length, 0, 0, 0, 0);
            var query = new GetMessagesQuery(1, MessageType.Unknown, search.Text, [], 0, expected.Length,
                window, global ? null : new Peer(PeerType.User, 2), 1, 0, JoinedChannelIdList: [7],
                SearchMode: search.Mode) { IsSearchGlobal = global, CommunityOnly = community, OffsetRate = global ? offset : 0, OffsetRateId = offset };
            (await pages.ExecuteQueryAsync(query, default)).Select(x => x.MessageId).ShouldBe(expected);
            (await counts.ExecuteQueryAsync(new GetMessagesCountQuery(query), default)).ShouldBe(total);
        }

        await Check(" @ ", [2], 1);
        await Check("@", [8, 2], 2, global: true);
        await Check("@", [8], 1, global: true, community: true);
        await Check("#m", [5, 2], 2, global: true);
        await Check("#m", [2], 2, 5);
        await Check("QuOtE", [3], 1);
        await Check("quotes", [3], 2, 8, true);
        await Check("\"слово\"", [4, 1], 2);
        foreach (var sign in new[] { "+", "-" })
        {
            MessageSearch.Parse(sign, false).Mode.ShouldBe(MessageSearchMode.Text);
            await Check(sign, [5, 4], 5);
            await Check(sign, [3, 2], 5, 4);
        }
    }

    [RequiresMongoDbFact]
    public async Task Saved_and_regular_search_hash_only_the_page_but_report_total_matches()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var rows = Enumerable.Range(1, 3).Select(id => new BsonDocument
        {
            { "_id", id.ToString() }, { "OwnerPeerId", 1L }, { "ToPeerId", 1L },
            { "ToPeerType", (int)PeerType.Self }, { "MessageId", id },
            { "Message", id == 3 ? "words" : "word!" }
        });
        await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertManyAsync(rows);
        var peers = new Mock<IPeerHelper>();
        peers.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), 1)).Returns(new Peer(PeerType.Self, 1));
        var service = new Mock<IMessageAppService>();
        var message = Mock.Of<MyTelegram.ReadModel.Interfaces.IMessageReadModel>(m => m.MessageId == 2);
        service.Setup(s => s.SearchAsync(It.Is<SearchInput>(i => i.SearchMode == MessageSearchMode.ExactWord)))
            .ReturnsAsync(new GetMessageOutput { MessageList = [message], TotalCount = 2 });
        var handler = new SearchHandler(service.Object, Mock.Of<ITokenizer>(), peers.Object,
            Mock.Of<IAccessHashHelper2>(), Mock.Of<IChannelAppService>(), Mock.Of<IGetHistoryConverterService>(),
            Mock.Of<IQueryProcessor>(), db, Mock.Of<IMessageEncryptionHelper>());
        var method = typeof(SearchHandler).GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var input = Mock.Of<IRequestInput>(i => i.UserId == 1);
        foreach (var saved in new[] { true, false })
        {
            var request = new MyTelegram.Schema.Messages.RequestSearch
            {
                Peer = new TInputPeerSelf(), SavedPeerId = saved ? new TInputPeerSelf() : null,
                Q = "\"word\"", Filter = new TInputMessagesFilterEmpty(), Limit = 1,
                Hash = VectorHashHelper.ComputeHash([2L])
            };
            var result = await (Task<IMessages>)method.Invoke(handler, [input, request])!;
            result.ShouldBeOfType<TMessagesNotModified>().Count.ShouldBe(2);
        }
    }
}
