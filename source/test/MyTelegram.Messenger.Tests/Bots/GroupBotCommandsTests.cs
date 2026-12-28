using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Services.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Entities;
using StackExchange.Redis;
using SendCommand = MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral.SendMessageHandler;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Bots;

public class GroupBotCommandsTests
{
    [RequiresMongoDbFact]
    public async Task Group_menus_respect_membership_scope_language_and_existing_users()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long chat = 1000, user = 321, bot = 600000000101;
        var input = Mock.Of<IRequestInput>(x => x.UserId == user && x.PermAuthKeyId == 42);
        var group = new Mock<IChannelReadModel>();
        group.SetupGet(x => x.AdminList).Returns([]);
        group.SetupGet(x => x.ChannelId).Returns(chat);
        var member = new Mock<IChannelMemberReadModel>();
        member.SetupGet(x => x.UserId).Returns(user);
        member.SetupGet(x => x.ChannelId).Returns(chat);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(x => x.ProcessAsync(new GetDeviceByAuthKeyIdQuery(42), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDeviceReadModel>(d => d.LangCode == "ru-RU"));
        queries.Setup(x => x.ProcessAsync(It.IsAny<GetBotMembersByChannelIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 3).Select(i => Mock.Of<IChannelMemberReadModel>(m => m.UserId == bot + i)).ToArray());
        var users = new Mock<IUserConverterService>();
        users.Setup(x => x.GetUserListAsync(input, It.IsAny<List<long>>(), true, false)).ReturnsAsync(
            [new TUser { Id = bot + 1, Bot = true }, new TUser { Id = bot, Bot = true },
             new TUser { Id = bot + 2, Bot = true, Deleted = true }]);
        var menus = new GroupBotCommands(queries.Object, users.Object, mongo.Database);
        var commands = mongo.Database.GetCollection<BsonDocument>("bot_commands");
        Task Save(string scope, string lang, string name, long? peer = null, long? target = null, long id = bot) =>
            commands.InsertOneAsync(new BsonDocument
            {
                ["BotId"] = id, ["ScopeType"] = "TBotCommandScope" + scope, ["LangCode"] = lang,
                ["PeerId"] = peer, ["UserId"] = target,
                ["Commands"] = BotFatherBotService.ParseWebCommands(name + " - Description")
            });
        await Save("Default", "ru-ru", "default");
        await Save("Users", "ru", "private");
        await Save("Chats", "", "generic");
        await Save("Chats", "ru", "local");
        await Save("ChatAdmins", "", "admin");
        await Save("PeerUser", "ru", "other", chat, user + 1);
        await Save("Peer", "ru", "wrongchat", chat + 1);
        await Save("Default", "", "fallback", id: bot + 1);

        async Task<string[]> Read()
        {
            var full = new TChannelFull { BotInfo = [] };
            var result = new Schema.Messages.TChatFull
            {
                FullChat = full, Users = [new TUser { Id = 7 }, new TUser { Id = bot, Bot = true }], Chats = []
            };
            await menus.ApplyAsync(input, group.Object, member.Object, result);
            if (full.BotInfo.Count > 0)
            {
                Assert.Equal(new long[] { 7, bot, bot + 1 }, result.Users.Select(x => x.Id));
                Assert.Equal(new long?[] { bot, bot + 1 }, full.BotInfo.Cast<TBotInfo>().Select(x => x.UserId));
            }
            return full.BotInfo.Cast<TBotInfo>().Select(x => ((TBotCommand)Assert.Single(x.Commands!)).Command).ToArray();
        }
        member.SetupGet(x => x.Left).Returns(true);
        Assert.Empty(await Read());
        member.SetupGet(x => x.Left).Returns(false);
        Assert.Equal(new[] { "local", "fallback" }, await Read());
        member.SetupGet(x => x.IsAdmin).Returns(true);
        Assert.Equal(new[] { "admin", "fallback" }, await Read());
        await Save("Peer", "", "group", chat);
        Assert.Equal(new[] { "group", "fallback" }, await Read());
        await Save("PeerAdmins", "", "groupadmin", chat);
        Assert.Equal(new[] { "groupadmin", "fallback" }, await Read());
        await Save("PeerUser", "", "personal", chat, user);
        Assert.Equal(new[] { "personal", "fallback" }, await Read());
    }

    [RequiresMongoDbFact]
    public async Task Private_command_only_reaches_receiver_and_other_sender_sessions()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long chat = 800000000101, user = 2100001, bot = 600000000101;
        var input = Mock.Of<IRequestInput>(x => x.UserId == user && x.PermAuthKeyId == 42);
        var group = new Mock<IChannelReadModel>();
        group.SetupGet(x => x.AdminList).Returns([]);
        group.SetupGet(x => x.ChannelId).Returns(chat);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(new GetChannelByIdQuery(chat), It.IsAny<CancellationToken>())).ReturnsAsync(group.Object);
        queries.Setup(q => q.ProcessAsync(new GetUserByIdQuery(bot), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(x => x.Bot && x.UserName == "demo_bot"));
        foreach (var member in new[] { user, bot })
            queries.Setup(q => q.ProcessAsync(new GetChannelMemberByUserIdQuery(chat, member), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Mock.Of<IChannelMemberReadModel>(x => x.UserId == member && x.ChannelId == chat));
        var entries = BotFatherBotService.ChangeWebCommands([], "secret - Ask privately", "", false, true);
        await mongo.Database.GetCollection<BsonDocument>("bot_commands").InsertOneAsync(new BsonDocument
        {
            ["BotId"] = bot, ["ScopeType"] = nameof(TBotCommandScopeChats), ["LangCode"] = "", ["Commands"] = entries
        });
        var cache = new Mock<IDatabase>();
        var values = new Dictionary<RedisKey, RedisValue>();
        cache.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
            It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, RedisValue value, TimeSpan? _, bool _, When when, CommandFlags _) =>
            {
                if (when == When.NotExists && values.ContainsKey(key)) return false;
                values[key] = value;
                return true;
            });
        var transaction = new Mock<ITransaction>();
        cache.Setup(d => d.CreateTransaction(It.IsAny<object?>())).Returns(transaction.Object);
        transaction.Setup(t => t.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
            It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Returns((RedisKey key, RedisValue value, TimeSpan? ttl, bool keep, When when, CommandFlags flags) =>
                cache.Object.StringSetAsync(key, value, ttl, keep, when, flags));
        transaction.Setup(t => t.ExecuteAsync(It.IsAny<CommandFlags>())).ReturnsAsync(true);
        long sequence = 0;
        cache.Setup(d => d.StringIncrementAsync(It.IsAny<RedisKey>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(() => ++sequence);
        cache.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, CommandFlags _) => values.GetValueOrDefault(key));
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(cache.Object);
        var sender = new RecordingObjectMessageSender();
        var entities = new Mock<IMessageEntityService>();
        entities.Setup(x => x.ProcessAsync(It.IsAny<string>(), null, It.IsAny<Peer>(), null)).ReturnsAsync(MessageEntityProcessingResult.Empty);
        var service = new EphemeralService(queries.Object, new PeerHelper(), Mock.Of<IAccessHashHelper2>(), null!,
            new GroupBotCommands(queries.Object, null!, mongo.Database), entities.Object,
            new EphemeralStore(redis.Object, Mock.Of<MyTelegram.Domain.Shared.IMessageEncryptionHelper>()), sender,
            Mock.Of<IBlockCacheAppService>(), Mock.Of<IAppConfigHelper>(), null!, mongo.Database, null!, null!,
            null!, null!, null!);
        var handler = new SendCommand(service);
        var send = new Schema.Ephemeral.RequestSendMessage
        {
            Peer = new TInputPeerChannel { ChannelId = chat }, ReceiverId = new TInputUser { UserId = bot },
            RandomId = 123, Message = "/secret@someone_else"
        };
        await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(input, send));
        send.Message = "/public";
        await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(input, send));
        Assert.Empty(sender.Pushed);
        send.Message = "/secret@Demo_Bot text";
        var result = Assert.IsType<TRpcResult>(await handler.HandleAsync(input, send));
        var updates = Assert.IsType<TUpdates>(result.Result);
        Assert.Equal(123, Assert.IsType<TUpdateMessageID>(updates.Updates[0]).RandomId);
        Assert.Equal(2, sender.Pushed.Count);
        for (var i = 0; i < 2; ++i)
        {
            var args = sender.Pushed[i];
            Assert.Equal(new Peer(PeerType.User, i == 0 ? bot : user), args.Peer);
            Assert.Equal(i == 0 ? null : (long?)42, args.ExcludeAuthKeyId);
            var delivery = Assert.IsType<TUpdates>(args.Data);
            var message = Assert.IsType<TEphemeralMessage>(Assert.IsType<TUpdateNewEphemeralMessage>(Assert.Single(delivery.Updates)).Message);
            Assert.Equal(i == 1, message.Out);
            Assert.Equal(bot, message.ReceiverId);
            Assert.Equal(chat, Assert.IsType<TPeerChannel>(message.PeerId).ChannelId);
            Assert.Equal(send.Message, message.Message);
        }
        await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(input, send));
        var responder = Mock.Of<IRequestInput>(x => x.UserId == bot && x.PermAuthKeyId == 43);
        var router = new BotCustomRequestRouter(mongo.Database, queries.Object, null!, null!);
        var parameters = System.Text.Json.JsonSerializer.SerializeToElement(new { scope = new { type = "all_group_chats" } });
        var json = await router.ExecuteAsync(responder, Mock.Of<IUserReadModel>(x => x.UserId == bot && x.Bot), "getMyCommands", parameters);
        using var menu = System.Text.Json.JsonDocument.Parse(json);
        Assert.True(menu.RootElement[0].GetProperty("is_ephemeral").GetBoolean());
        var answer = new Schema.Ephemeral.RequestSendMessage
        {
            Peer = send.Peer, ReceiverId = new TInputUser { UserId = user }, RandomId = 124, Message = "Private answer"
        };
        await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(responder, answer));
        var id = Assert.IsType<TUpdateMessageID>(updates.Updates[0]).Id;
        answer.ReplyTo = new TInputReplyToEphemeralMessage { Id = id + 1 };
        await Assert.ThrowsAsync<RpcException>(() => handler.HandleAsync(responder, answer));
        Assert.Equal(2, sender.Pushed.Count);
        answer.ReplyTo = new TInputReplyToEphemeralMessage { Id = id };
        await handler.HandleAsync(responder, answer);
        Assert.Equal(4, sender.Pushed.Count);
        Assert.Equal(new Peer(PeerType.User, user), sender.Pushed[2].Peer);
        var incoming = Assert.IsType<TUpdates>(sender.Pushed[2].Data);
        var response = Assert.IsType<TEphemeralMessage>(Assert.IsType<TUpdateNewEphemeralMessage>(Assert.Single(incoming.Updates)).Message);
        var reply = Assert.IsType<TMessageReplyHeader>(response.ReplyTo);
        Assert.True(reply.ReplyToEphemeral);
        Assert.Equal(id, reply.ReplyToMsgId);
        Assert.DoesNotContain(values.Values, v => v.ToString().Contains(send.Message) || v.ToString().Contains(answer.Message));
    }

    [RedisFact]
    public async Task Ephemeral_edits_callbacks_and_deletion_are_bound_to_the_original_pair()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TESTGRAM_TEST_REDIS")!);
        using var mongo = EmbeddedMongoServer.Start();
        var store = new EphemeralStore(redis, Mock.Of<MyTelegram.Domain.Shared.IMessageEncryptionHelper>());
        const long bot = 600000000101, user = 2100001, chat = 800000000102;
        var peer = new TInputPeerChannel { ChannelId = chat };
        var receiver = new TInputUser { UserId = user };
        var writer = Mock.Of<IRequestInput>(x => x.UserId == bot);
        var reader = Mock.Of<IRequestInput>(x => x.UserId == user);
        var stranger = Mock.Of<IRequestInput>(x => x.UserId == 123);
        var queries = new Mock<IQueryProcessor>();
        var group = new Mock<IChannelReadModel>();
        group.SetupGet(x => x.AdminList).Returns([]);
        queries.Setup(q => q.ProcessAsync(new GetChannelByIdQuery(chat), It.IsAny<CancellationToken>())).ReturnsAsync(group.Object);
        queries.Setup(q => q.ProcessAsync(new GetUserByIdQuery(bot), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(x => x.Bot));
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IChannelMemberReadModel>());
        var entities = new Mock<IMessageEntityService>();
        entities.Setup(x => x.ProcessAsync(It.IsAny<string>(), null, It.IsAny<Peer>(), null)).ReturnsAsync(MessageEntityProcessingResult.Empty);
        var sender = new RecordingObjectMessageSender();
        var callbacks = new Mock<IBotUpdatesSender>();
        callbacks.Setup(c => c.SendQueryAndWaitAsync("pending_callback_queries", It.IsAny<long>(), bot,
            It.Is<TUpdateEphemeralBotCallbackQuery>(u => u.UserId == user && ((TEphemeralMessage)u.Message).Message == "edited"),
            It.IsAny<BsonDocument>(), null)).ReturnsAsync(new BotQueryResult(true, null, new BsonDocument("message", "done")));
        var service = new EphemeralService(queries.Object, new PeerHelper(), Mock.Of<IAccessHashHelper2>(), null!,
            new GroupBotCommands(queries.Object, null!, mongo.Database), entities.Object, store, sender,
            Mock.Of<IBlockCacheAppService>(), Mock.Of<IAppConfigHelper>(), null!, mongo.Database, null!, null!,
            null!, callbacks.Object, null!);
        var message = new TEphemeralMessage
        {
            PeerId = new TPeerChannel { ChannelId = chat }, FromId = new TPeerUser { UserId = bot },
            ReceiverId = user, Message = "original", ReplyMarkup = new TReplyInlineMarkup
            {
                Rows = [new TKeyboardInlineButtonRow { Buttons = [new TKeyboardInlineButton
                {
                    Text = "OK", Type = new TInlineButtonTypeCallback { Data = new byte[] { 1 } }
                }] }]
            }
        };
        await store.CreateAsync(chat, bot, Random.Shared.NextInt64(), message);
        var stale = await store.ReadAsync(new Peer(PeerType.Channel, chat), message.Id, bot, user);
        var edit = new Schema.Ephemeral.RequestEditMessage { Peer = peer, ReceiverId = receiver, Id = message.Id, Message = "edited" };
        await Assert.ThrowsAsync<RpcException>(() => service.EditAsync(stranger, edit));
        edit.Peer = null;
        await service.EditAsync(writer, edit);
        Assert.InRange((await redis.GetDatabase().KeyTimeToLiveAsync(stale.Key))!.Value.TotalSeconds, 1, 900);
        await Assert.ThrowsAsync<RpcException>(() => store.ChangeAsync(chat, stale, true));
        var callback = new Schema.Ephemeral.RequestGetCallbackAnswer { Peer = peer, Id = message.Id, Data = new byte[] { 3 } };
        await Assert.ThrowsAsync<RpcException>(() => service.CallbackAsync(reader, callback));
        callback.Data = new byte[] { 1 };
        await Assert.ThrowsAsync<RpcException>(() => service.CallbackAsync(stranger, callback));
        Assert.Equal("done", Assert.IsType<Schema.Messages.TBotCallbackAnswer>(await service.CallbackAsync(reader, callback)).Message);
        var report = new Schema.Ephemeral.RequestReportMessage { Peer = peer, Id = message.Id, Option = "submit:spam"u8.ToArray(), Message = "" };
        await Assert.ThrowsAsync<RpcException>(() => service.ReportAsync(stranger, report));
        Assert.IsType<TReportResultReported>(await service.ReportAsync(reader, report));
        var saved = await mongo.Database.GetCollection<BsonDocument>("message_reports").Find(new BsonDocument("ephemeral", true)).SingleAsync();
        Assert.Equal(bot, saved["author_id"].ToInt64());
        var delete = new Schema.Ephemeral.RequestDeleteMessage { Peer = peer, ReceiverId = receiver, Id = message.Id };
        await Assert.ThrowsAsync<RpcException>(() => service.DeleteAsync(reader, delete));
        delete.Peer = null;
        await service.DeleteAsync(writer, delete);
        await Assert.ThrowsAsync<RpcException>(() => service.EditAsync(writer, edit));
        Assert.Equal(4, sender.Pushed.Count);
        Assert.All(sender.Pushed, update => Assert.Equal(PeerType.User, update.Peer.PeerType));
    }

    [RequiresMongoDbFact]
    public async Task Guard_webview_is_bound_to_applicant_and_current_guard_and_decided_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long chat = 800000000101, user = 2100001, bot = 600000000101;
        var input = Mock.Of<IRequestInput>(x => x.UserId == user && x.Layer == 237 && x.AuthKeyId == 99);
        var group = new Mock<IChannelReadModel>();
        var rights = new ChatAdminRights { InviteUsers = true };
        group.SetupGet(x => x.AdminList).Returns([new ChatAdmin(1, false, bot, rights, "")]);
        group.SetupGet(x => x.ChannelId).Returns(chat);
        group.SetupGet(x => x.GuardBotId).Returns(bot);
        group.SetupGet(x => x.JoinRequest).Returns(true);
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(new GetChannelByIdQuery(chat), It.IsAny<CancellationToken>())).ReturnsAsync(group.Object);
        queries.Setup(q => q.ProcessAsync(new GetUserByIdQuery(user), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(x => x.UserId == user && x.FirstName == "Test"));
        queries.Setup(q => q.ProcessAsync(new GetChannelMemberByUserIdQuery(chat, bot), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IChannelMemberReadModel>(x => x.UserId == bot && x.ChannelId == chat));
        var users = new Mock<IUserConverterService>();
        users.Setup(x => x.GetUserAsync(input, bot, true, false)).ReturnsAsync(new TUser { Id = bot, Bot = true, BotGuard = true });
        var rows = mongo.Database.GetCollection<BsonDocument>("botfather-bot-state");
        await rows.InsertOneAsync(new BsonDocument { ["BotUserId"] = bot, ["Guard"] = true });
        var values = new Dictionary<RedisKey, RedisValue>();
        var cache = new Mock<IDatabase>();
        cache.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, TimeSpan?, bool, When, CommandFlags>((key, value, _, _, _, _) => values[key] = value).ReturnsAsync(true);
        var transaction = new Mock<ITransaction>();
        cache.Setup(d => d.CreateTransaction(It.IsAny<object?>())).Returns(transaction.Object);
        transaction.Setup(t => t.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(),
            It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Returns((RedisKey key, RedisValue value, TimeSpan? ttl, bool keep, When when, CommandFlags flags) =>
                cache.Object.StringSetAsync(key, value, ttl, keep, when, flags));
        transaction.Setup(t => t.ExecuteAsync(It.IsAny<CommandFlags>())).ReturnsAsync(true);
        long sequence = 0;
        cache.Setup(d => d.StringIncrementAsync(It.IsAny<RedisKey>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(() => ++sequence);
        cache.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, CommandFlags _) => values.GetValueOrDefault(key));
        cache.Setup(d => d.LockReleaseAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, RedisValue value, CommandFlags _) => values.GetValueOrDefault(key) == value && values.Remove(key));
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(cache.Object);
        var sender = new RecordingObjectMessageSender();
        var updates = new Mock<IBotUpdatesSender>();
        var sessions = new Mock<IWebViewSessionStore>();
        var guard = new BotGuardService(mongo.Database, redis.Object, queries.Object, updates.Object, users.Object,
            sender, null!, null!, null!, null!, sessions.Object);
        var sentCount = 0;
        IJoinChatBotResult decision = new TJoinChatBotResultWebView { Url = "https://guard.example.org/" };
        updates.Setup(u => u.SendQueryAndWaitAsync(It.IsAny<string>(), It.IsAny<long>(), bot, It.IsAny<IUpdate>(), null, null))
            .Returns(async (string collection, long id, long target, IUpdate update, BsonDocument? _, TimeSpan? _) =>
            {
                sentCount++;
                var sent = Assert.IsType<TUpdateBotChatInviteRequester>(update);
                Assert.Equal(user, sent.UserId);
                Assert.Equal(id, sent.QueryId);
                var pending = mongo.Database.GetCollection<BsonDocument>(collection);
                await pending.InsertOneAsync(new BsonDocument
                {
                    ["_id"] = $"{collection}-{id}", ["bot_id"] = target, ["responded_at"] = 0,
                    ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                });
                await Assert.ThrowsAsync<RpcException>(() => guard.DecideAsync(bot + 1, id, new TJoinChatBotResultApproved()));
                await guard.DecideAsync(bot, id, decision);
                var response = await pending.FindOneAndDeleteAsync(new BsonDocument("bot_id", bot));
                return new BotQueryResult(response["success"].AsBoolean, null, response);
            });
        var (_, current) = await guard.AskAsync(input, group.Object, null, new TChatInvitePublicJoinRequests());
        var view = Assert.IsType<MyTelegram.Schema.Messages.TChatInviteJoinResultWebView>(current);
        Assert.Equal(bot, view!.BotId);
        sessions.Setup(x => x.GetLaunchSettingsAsync(bot)).ReturnsAsync(("test-signing-key", true));
        await Assert.ThrowsAsync<RpcException>(() => guard.OpenAsync(Mock.Of<IRequestInput>(x => x.UserId == user + 1), view.QueryId));
        var launch = await guard.OpenAsync(input, view.QueryId);
        Assert.StartsWith("https://guard.example.org/#tgWebAppData=", launch.Url);
        Assert.Equal(view.QueryId, launch.QueryId);
        rights.InviteUsers = false;
        await Assert.ThrowsAsync<RpcException>(() => guard.DecideAsync(bot, view.QueryId, new TJoinChatBotResultDeclined()));
        rights.InviteUsers = true;
        await guard.DecideAsync(bot, view.QueryId, new TJoinChatBotResultDeclined());
        await Assert.ThrowsAsync<RpcException>(() => guard.DecideAsync(bot, view.QueryId, new TJoinChatBotResultDeclined()));
        var pushed = Assert.Single(sender.Pushed);
        Assert.Equal(user, pushed.Peer.PeerId);
        var closed = Assert.IsType<TUpdateJoinChatWebViewDecision>(Assert.Single(Assert.IsType<TUpdates>(pushed.Data).Updates));
        Assert.IsType<TJoinChatBotResultDeclined>(closed.Result);
        Assert.Equal(view.QueryId, closed.QueryId);
        values["gateway:layer:ak:63"] = 227;
        var (_, oldView) = await guard.AskAsync(input, group.Object, null, new TChatInvitePublicJoinRequests());
        var old = Assert.IsType<MyTelegram.Messenger.Converters.Layer227.ChatInviteJoinResultWebView>(oldView);
        Assert.Equal(bot, old.BotId);
        var embedded = Assert.IsType<TWebViewResultUrl>(old.WebView);
        Assert.True(embedded.SameOrigin);
        Assert.StartsWith("https://guard.example.org/#tgWebAppData=", embedded.Url);
        Assert.Equal((await guard.OpenAsync(input, embedded.QueryId!.Value)).QueryId, embedded.QueryId);
        decision = new TJoinChatBotResultApproved();
        Assert.True((await guard.AskAsync(input, group.Object, null, new TChatInvitePublicJoinRequests())).Approved);
        decision = new TJoinChatBotResultQueued();
        var queued = await guard.AskAsync(input, group.Object, null, new TChatInvitePublicJoinRequests());
        Assert.False(queued.Approved);
        Assert.Null(queued.View);
        decision = new TJoinChatBotResultDeclined();
        await Assert.ThrowsAsync<RpcException>(() => guard.AskAsync(input, group.Object, null, new TChatInvitePublicJoinRequests()));
        await rows.UpdateOneAsync(new BsonDocument("BotUserId", bot), Builders<BsonDocument>.Update.Set("AccessRestricted", true));
        var restricted = await guard.AskAsync(input, group.Object, null, new TChatInvitePublicJoinRequests());
        Assert.False(restricted.Approved);
        Assert.Null(restricted.View);
        Assert.Equal(5, sentCount);
    }
}
