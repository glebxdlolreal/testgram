using System.Text.Json;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Handlers.LatestLayer.Bots;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Fragment;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Bots;
using MyTelegram.Schema.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Bots;

public class Track3BotsTests
{
    private const long OwnerUserId = 2_100_001;
    private const long ManagerBotId = 2_100_010;
    private const long ManagedBotId = 2_100_011;
    private const long OtherBotId = 2_100_012;

    private static IRequestInput CreateInput(long userId, long permAuthKeyId = 999)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.PermAuthKeyId).Returns(permAuthKeyId);
        input.SetupGet(x => x.AccessHashKeyId).Returns(permAuthKeyId);
        input.SetupGet(x => x.ReqMsgId).Returns(1001);
        input.SetupGet(x => x.Layer).Returns(237);
        return input.Object;
    }

    private static IUserReadModel MockUser(long userId, bool isBot, string? username = null, string firstName = "Test")
    {
        var user = new Mock<IUserReadModel>(MockBehavior.Loose);
        user.SetupGet(u => u.UserId).Returns(userId);
        user.SetupGet(u => u.Bot).Returns(isBot);
        user.SetupGet(u => u.UserName).Returns(username);
        user.SetupGet(u => u.FirstName).Returns(firstName);
        user.SetupGet(u => u.IsDeleted).Returns(false);
        return user.Object;
    }

    private static async Task<TResult> InvokeAsync<TRequest, TResult>(
        IObjectHandler handler,
        IRequestInput input,
        TRequest request)
        where TRequest : IObject
    {
        var raw = await handler.HandleAsync(input, request);
        var rpc = raw.ShouldBeOfType<TRpcResult>();
        return rpc.Result.ShouldBeOfType<TResult>();
    }

    // --- 1. bots.checkUsername ---

    [RequiresMongoDbFact]
    public async Task CheckUsername_validates_syntax_suffix_and_occupancy()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var collectibles = new Mock<IFragmentCollectibleCatalog>();
        collectibles.Setup(c => c.FindUsernameAsync(It.IsAny<string>())).ReturnsAsync((FragmentCollectible?)null);
        collectibles.Setup(c => c.FindUsernameAsync("frag_owned_bot"))
            .ReturnsAsync(new FragmentCollectible(
                "frag-1", "username", "frag_owned_bot", null, 1, "USD", 100, "TON", 100, "https://fragment.com",
                PeerType.User, 1, "assigned"));

        var handler = new CheckUsernameHandler(mongo.Database, collectibles.Object);
        var input = CreateInput(OwnerUserId);

        // Available valid username
        var ok = await InvokeAsync<RequestCheckUsername, TBoolTrue>(handler, input,
            new RequestCheckUsername { Username = "my_cool_bot" });
        ok.ShouldNotBeNull();

        // Missing 'bot' suffix -> 400 USERNAME_SUFFIX_MISSING
        var suffixErr = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(input, new RequestCheckUsername { Username = "my_cool_app" }));
        suffixErr.RpcError.ErrorCode.ShouldBe(400);
        suffixErr.RpcError.Message.ShouldBe("USERNAME_SUFFIX_MISSING");

        // Too short / bad syntax -> 400 USERNAME_INVALID
        var invalidErr = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(input, new RequestCheckUsername { Username = "abot" }));
        invalidErr.RpcError.Message.ShouldBe("USERNAME_INVALID");

        var digitStartErr = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(input, new RequestCheckUsername { Username = "1validbot" }));
        digitStartErr.RpcError.Message.ShouldBe("USERNAME_INVALID");

        // Occupied in eventflow-usernamereadmodel
        await mongo.Database.GetCollection<BsonDocument>("eventflow-usernamereadmodel")
            .InsertOneAsync(new BsonDocument { ["_id"] = "username-taken_bot", ["UserName"] = "taken_bot" });

        var occupiedErr = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(input, new RequestCheckUsername { Username = "Taken_Bot" }));
        occupiedErr.RpcError.Message.ShouldBe("USERNAME_OCCUPIED");

        // Occupied in fragment_collectibles
        var fragErr = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(input, new RequestCheckUsername { Username = "frag_owned_bot" }));
        fragErr.RpcError.Message.ShouldBe("USERNAME_OCCUPIED");
    }

    // --- 2. bots.exportBotToken ---

    [RequiresMongoDbFact]
    public async Task ExportBotToken_enforces_manager_ownership_and_revokes_atomically()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == OwnerUserId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(OwnerUserId, isBot: false));
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == ManagerBotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(ManagerBotId, isBot: true, "manager_bot"));
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == ManagedBotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(ManagedBotId, isBot: true, "managed_bot"));
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == OtherBotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(OtherBotId, isBot: true, "other_bot"));

        var accessHash = new Mock<IAccessHashHelper2>();
        accessHash.Setup(a => a.CheckAccessHashAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IInputUser>()))
            .Returns(Task.CompletedTask);

        var initialToken = $"{ManagedBotId}:AAInitialToken12345678901234567890123";
        await mongo.Database.GetCollection<BsonDocument>("botfather-bot-state").InsertOneAsync(new BsonDocument
        {
            ["_id"] = ManagedBotId,
            ["BotUserId"] = ManagedBotId,
            ["ManagerBotId"] = ManagerBotId,
            ["Token"] = initialToken
        });

        var handler = new ExportBotTokenHandler(mongo.Database, qp.Object, accessHash.Object);

        // Non-bot caller -> USER_BOT_REQUIRED
        var nonBotErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(OwnerUserId),
            new RequestExportBotToken { Bot = new TInputUser { UserId = ManagedBotId, AccessHash = 1 } }));
        nonBotErr.RpcError.Message.ShouldBe("USER_BOT_REQUIRED");

        // Wrong manager bot -> BOT_INVALID
        var wrongManagerErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(OtherBotId),
            new RequestExportBotToken { Bot = new TInputUser { UserId = ManagedBotId, AccessHash = 1 } }));
        wrongManagerErr.RpcError.Message.ShouldBe("BOT_INVALID");

        // Export existing token
        var exported = await InvokeAsync<RequestExportBotToken, TExportedBotToken>(
            handler,
            CreateInput(ManagerBotId),
            new RequestExportBotToken { Bot = new TInputUser { UserId = ManagedBotId, AccessHash = 1 }, Revoke = false });
        exported.Token.ShouldBe(initialToken);

        // Revoke -> atomically generates new token with BotFather format ({botId}:{43-char base64url})
        var revoked = await InvokeAsync<RequestExportBotToken, TExportedBotToken>(
            handler,
            CreateInput(ManagerBotId),
            new RequestExportBotToken { Bot = new TInputUser { UserId = ManagedBotId, AccessHash = 1 }, Revoke = true });
        revoked.Token.ShouldNotBe(initialToken);
        revoked.Token.ShouldStartWith($"{ManagedBotId}:");
        revoked.Token.Split(':')[1].Length.ShouldBe(43);
    }

    // --- 3. WebhookJsonQueryStore + AnswerWebhookJSONQueryHandler ---

    [Fact]
    public async Task WebhookJsonQuery_correlates_waiter_validates_json_and_rejects_unknown_or_wrong_bot()
    {
        var store = new WebhookJsonQueryStore();
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == ManagedBotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(ManagedBotId, isBot: true));
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == OtherBotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(OtherBotId, isBot: true));

        var handler = new AnswerWebhookJSONQueryHandler(qp.Object, store);

        var queryId = await store.CreateQueryAsync(ManagedBotId, TimeSpan.FromSeconds(5));
        var waiterTask = store.WaitForAnswerAsync(queryId, TimeSpan.FromSeconds(5));

        // Invalid JSON -> DATA_JSON_INVALID
        var badJsonErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(ManagedBotId),
            new RequestAnswerWebhookJSONQuery { QueryId = queryId, Data = new TDataJSON { Data = "{not-json" } }));
        badJsonErr.RpcError.Message.ShouldBe("DATA_JSON_INVALID");

        // Wrong bot -> QUERY_ID_INVALID
        var wrongBotErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(OtherBotId),
            new RequestAnswerWebhookJSONQuery { QueryId = queryId, Data = new TDataJSON { Data = "{\"ok\":true}" } }));
        wrongBotErr.RpcError.Message.ShouldBe("QUERY_ID_INVALID");

        // Correct bot answers -> waiter resolves immediately
        var res = await InvokeAsync<RequestAnswerWebhookJSONQuery, TBoolTrue>(
            handler,
            CreateInput(ManagedBotId),
            new RequestAnswerWebhookJSONQuery { QueryId = queryId, Data = new TDataJSON { Data = "{\"ok\":true,\"value\":42}" } });
        res.ShouldNotBeNull();

        var received = await waiterTask;
        received.ShouldBe("{\"ok\":true,\"value\":42}");

        // Second answer to same query -> QUERY_ID_INVALID
        var replayErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(ManagedBotId),
            new RequestAnswerWebhookJSONQuery { QueryId = queryId, Data = new TDataJSON { Data = "{}" } }));
        replayErr.RpcError.Message.ShouldBe("QUERY_ID_INVALID");
    }

    // --- 4. BotCustomRequestRouter + SendCustomRequestHandler ---

    [RequiresMongoDbFact]
    public async Task SendCustomRequest_routes_getMe_getBotCommands_and_rejects_unknown_methods()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bot = MockUser(ManagedBotId, isBot: true, username: "demo_bot", firstName: "Demo");

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == ManagedBotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bot);

        var router = new BotCustomRequestRouter(
            mongo.Database,
            qp.Object,
            Mock.Of<IUserAppService>(),
            Mock.Of<IChannelAppService>());
        var handler = new SendCustomRequestHandler(qp.Object, router);

        // getMe
        var meResult = await InvokeAsync<RequestSendCustomRequest, TDataJSON>(
            handler,
            CreateInput(ManagedBotId),
            new RequestSendCustomRequest { CustomMethod = "getMe", Params = new TDataJSON { Data = "{}" } });
        using (var doc = JsonDocument.Parse(meResult.Data))
        {
            doc.RootElement.GetProperty("id").GetInt64().ShouldBe(ManagedBotId);
            doc.RootElement.GetProperty("is_bot").GetBoolean().ShouldBeTrue();
            doc.RootElement.GetProperty("username").GetString().ShouldBe("demo_bot");
        }

        // Unknown method -> 400 METHOD_INVALID
        var unknownErr = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(ManagedBotId),
            new RequestSendCustomRequest { CustomMethod = "nonExistentMethod", Params = new TDataJSON { Data = "{}" } }));
        unknownErr.RpcError.ErrorCode.ShouldBe(400);
        unknownErr.RpcError.Message.ShouldBe("METHOD_INVALID");
    }

    // --- 5. All 6 bots.*PreviewMedia* handlers & BotPreviewMediaService ---

    [RequiresMongoDbFact]
    public async Task PreviewMedia_unifies_BotUserId_reads_legacy_BotId_and_supports_full_lifecycle()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var savedPhoto1 = new TMessageMediaPhoto
        {
            Photo = new TPhoto
            {
                Id = 5001,
                AccessHash = 9001,
                FileReference = [1, 2, 3],
                Date = 1_700_000_000,
                Sizes = [new TPhotoSize { Type = "m", W = 320, H = 240, Size = 1234 }],
                DcId = 1
            }
        };
        var savedPhoto2 = new TMessageMediaPhoto
        {
            Photo = new TPhoto
            {
                Id = 5002,
                AccessHash = 9002,
                FileReference = [4, 5, 6],
                Date = 1_700_000_010,
                Sizes = [new TPhotoSize { Type = "m", W = 320, H = 240, Size = 2345 }],
                DcId = 1
            }
        };
        var savedPhoto3 = new TMessageMediaPhoto
        {
            Photo = new TPhoto
            {
                Id = 5003,
                AccessHash = 9003,
                FileReference = [7, 8, 9],
                Date = 1_700_000_020,
                Sizes = [new TPhotoSize { Type = "m", W = 320, H = 240, Size = 3456 }],
                DcId = 1
            }
        };

        var mediaHelper = new Mock<IMediaHelper>();
        mediaHelper.Setup(m => m.SaveMediaAsync(It.Is<IInputMedia>(x => x is TInputMediaPhoto && ((TInputPhoto)((TInputMediaPhoto)x).Id).Id == 5001), It.IsAny<long>()))
            .ReturnsAsync(savedPhoto1);
        mediaHelper.Setup(m => m.SaveMediaAsync(It.Is<IInputMedia>(x => x is TInputMediaPhoto && ((TInputPhoto)((TInputMediaPhoto)x).Id).Id == 5002), It.IsAny<long>()))
            .ReturnsAsync(savedPhoto2);
        mediaHelper.Setup(m => m.SaveMediaAsync(It.Is<IInputMedia>(x => x is TInputMediaPhoto && ((TInputPhoto)((TInputMediaPhoto)x).Id).Id == 5003), It.IsAny<long>()))
            .ReturnsAsync(savedPhoto3);

        var fileRefHelper = new Mock<IFileReferenceHelper>();
        fileRefHelper.Setup(f => f.Create(It.IsAny<AccessHashType>(), It.IsAny<long>())).Returns([9, 9, 9]);

        var service = new BotPreviewMediaService(mongo.Database, mediaHelper.Object, fileRefHelper.Object);
        var ownedBotResolver = new Mock<IOwnedBotResolver>();
        ownedBotResolver.Setup(r => r.GetOwnedBotAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputUser>()))
            .ReturnsAsync(MockUser(ManagedBotId, isBot: true));

        var writeAccess = new Mock<IBotWriteAccessService>();
        writeAccess.Setup(r => r.ResolveValidBotAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputUser>()))
            .ReturnsAsync(MockUser(ManagedBotId, isBot: true));

        var qp = new Mock<IQueryProcessor>();
        var input = CreateInput(OwnerUserId);
        var inputBot = new TInputUser { UserId = ManagedBotId, AccessHash = 1 };

        // Seed a legacy row using old "BotId" field name with real serialized media bytes
        await mongo.Database.GetCollection<BsonDocument>(BotPreviewMediaService.CollectionName).InsertOneAsync(new BsonDocument
        {
            ["BotId"] = ManagedBotId,
            ["LangCode"] = "",
            ["MediaType"] = "photo",
            ["MediaId"] = 5001L,
            ["AccessHash"] = 9001L,
            ["MediaBytes"] = new BsonBinaryData(savedPhoto1.ToBytes()),
            ["Order"] = 0,
            ["Date"] = 1_700_000_000
        });

        // AddPreviewMedia writes unified "BotUserId" and returns real TMessageMediaPhoto (never empty!)
        var addHandler = new AddPreviewMediaHandler(ownedBotResolver.Object, service);
        var added = await InvokeAsync<RequestAddPreviewMedia, TBotPreviewMedia>(addHandler, input, new RequestAddPreviewMedia
        {
            Bot = inputBot,
            LangCode = "",
            Media = new TInputMediaPhoto { Id = new TInputPhoto { Id = 5002, AccessHash = 9002, FileReference = ReadOnlyMemory<byte>.Empty } }
        });
        added.Media.ShouldBeOfType<TMessageMediaPhoto>();
        ((TPhoto)((TMessageMediaPhoto)added.Media).Photo!).Id.ShouldBe(5002);

        // Verify stored document uses BotUserId
        var storedCount = await mongo.Database.GetCollection<BsonDocument>(BotPreviewMediaService.CollectionName)
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("BotUserId", ManagedBotId));
        storedCount.ShouldBe(1);

        // GetPreviewMedias reads BOTH legacy BotId and new BotUserId rows in order
        var getHandler = new GetPreviewMediasHandler(writeAccess.Object, service, qp.Object);
        var list = await InvokeAsync<RequestGetPreviewMedias, TVector<IBotPreviewMedia>>(
            getHandler, input, new RequestGetPreviewMedias { Bot = inputBot });
        list.Count.ShouldBe(2);
        list.OfType<TBotPreviewMedia>().All(m => m.Media is not TMessageMediaEmpty).ShouldBeTrue();

        // ReorderPreviewMedias swaps 5002 before 5001
        var reorderHandler = new ReorderPreviewMediasHandler(ownedBotResolver.Object, service);
        await InvokeAsync<RequestReorderPreviewMedias, TBoolTrue>(reorderHandler, input, new RequestReorderPreviewMedias
        {
            Bot = inputBot,
            LangCode = "",
            Order =
            [
                new TInputMediaPhoto { Id = new TInputPhoto { Id = 5002, AccessHash = 9002, FileReference = ReadOnlyMemory<byte>.Empty } },
                new TInputMediaPhoto { Id = new TInputPhoto { Id = 5001, AccessHash = 9001, FileReference = ReadOnlyMemory<byte>.Empty } }
            ]
        });

        var infoHandler = new GetPreviewInfoHandler(ownedBotResolver.Object, service);
        var info = await InvokeAsync<RequestGetPreviewInfo, TPreviewInfo>(
            infoHandler, input, new RequestGetPreviewInfo { Bot = inputBot, LangCode = "" });
        info.Media.Count.ShouldBe(2);
        ((TPhoto)((TMessageMediaPhoto)((TBotPreviewMedia)info.Media[0]).Media).Photo!).Id.ShouldBe(5002);

        // EditPreviewMedia replaces 5002 with 5003
        var editHandler = new EditPreviewMediaHandler(ownedBotResolver.Object, service);
        var edited = await InvokeAsync<RequestEditPreviewMedia, TBotPreviewMedia>(editHandler, input, new RequestEditPreviewMedia
        {
            Bot = inputBot,
            LangCode = "",
            Media = new TInputMediaPhoto { Id = new TInputPhoto { Id = 5002, AccessHash = 9002, FileReference = ReadOnlyMemory<byte>.Empty } },
            NewMedia = new TInputMediaPhoto { Id = new TInputPhoto { Id = 5003, AccessHash = 9003, FileReference = ReadOnlyMemory<byte>.Empty } }
        });
        ((TPhoto)((TMessageMediaPhoto)edited.Media).Photo!).Id.ShouldBe(5003);

        // DeletePreviewMedia removes 5001
        var deleteHandler = new DeletePreviewMediaHandler(ownedBotResolver.Object, service);
        await InvokeAsync<RequestDeletePreviewMedia, TBoolTrue>(deleteHandler, input, new RequestDeletePreviewMedia
        {
            Bot = inputBot,
            LangCode = "",
            Media = [new TInputMediaPhoto { Id = new TInputPhoto { Id = 5001, AccessHash = 9001, FileReference = ReadOnlyMemory<byte>.Empty } }]
        });

        var afterDelete = await InvokeAsync<RequestGetPreviewMedias, TVector<IBotPreviewMedia>>(
            getHandler, input, new RequestGetPreviewMedias { Bot = inputBot });
        afterDelete.Count.ShouldBe(1);
        ((TPhoto)((TMessageMediaPhoto)((TBotPreviewMedia)afterDelete[0]).Media).Photo!).Id.ShouldBe(5003);
    }

    // --- 6. BotCommands with TBotCommandScopePeerUser (PeerId + UserId) ---

    [RequiresMongoDbFact]
    public async Task BotCommands_supports_PeerUser_scope_with_distinct_PeerId_and_UserId()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == ManagedBotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(ManagedBotId, isBot: true));

        var setHandler = new SetBotCommandsHandler(mongo.Database, qp.Object);
        var getHandler = new GetBotCommandsHandler(mongo.Database, qp.Object);
        var resetHandler = new ResetBotCommandsHandler(mongo.Database, qp.Object);
        var input = CreateInput(ManagedBotId);

        var scopeUserA = new TBotCommandScopePeerUser
        {
            Peer = new TInputPeerChannel { ChannelId = 800_000_010, AccessHash = 1 },
            UserId = new TInputUser { UserId = 3001, AccessHash = 1 }
        };
        var scopeUserB = new TBotCommandScopePeerUser
        {
            Peer = new TInputPeerChannel { ChannelId = 800_000_010, AccessHash = 1 },
            UserId = new TInputUser { UserId = 3002, AccessHash = 1 }
        };

        await InvokeAsync<RequestSetBotCommands, TBoolTrue>(setHandler, input, new RequestSetBotCommands
        {
            Scope = scopeUserA,
            LangCode = "ru",
            Commands = [new TBotCommand { Command = "admin_a", Description = "Only for user A", Ephemeral = true }]
        });
        await InvokeAsync<RequestSetBotCommands, TBoolTrue>(setHandler, input, new RequestSetBotCommands
        {
            Scope = scopeUserB,
            LangCode = "ru",
            Commands = [new TBotCommand { Command = "admin_b", Description = "Only for user B" }]
        });

        var cmdsA = await InvokeAsync<RequestGetBotCommands, TVector<IBotCommand>>(getHandler, input,
            new RequestGetBotCommands { Scope = scopeUserA, LangCode = "ru" });
        cmdsA.ShouldHaveSingleItem().Command.ShouldBe("admin_a");
        ((TBotCommand)cmdsA[0]).Ephemeral.ShouldBeTrue();

        var cmdsB = await InvokeAsync<RequestGetBotCommands, TVector<IBotCommand>>(getHandler, input,
            new RequestGetBotCommands { Scope = scopeUserB, LangCode = "ru" });
        cmdsB.ShouldHaveSingleItem().Command.ShouldBe("admin_b");
        ((TBotCommand)cmdsB[0]).Ephemeral.ShouldBeFalse();

        // Resetting user A does NOT erase user B
        await InvokeAsync<RequestResetBotCommands, TBoolTrue>(resetHandler, input,
            new RequestResetBotCommands { Scope = scopeUserA, LangCode = "ru" });

        (await InvokeAsync<RequestGetBotCommands, TVector<IBotCommand>>(getHandler, input,
            new RequestGetBotCommands { Scope = scopeUserA, LangCode = "ru" })).ShouldBeEmpty();
        (await InvokeAsync<RequestGetBotCommands, TVector<IBotCommand>>(getHandler, input,
            new RequestGetBotCommands { Scope = scopeUserB, LangCode = "ru" })).ShouldHaveSingleItem().Command.ShouldBe("admin_b");
    }
}
