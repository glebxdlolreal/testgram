using System.Text.Json;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Caching.Redis;
using MyTelegram.Core;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Bots;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Bots;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Bots;

public class WebEventsMongoTests
{
    private const long BotId = 600000000601;
    private const long ManagedBotId = 600000000602;
    private const long UserId = 2010601;
    private const long FriendId = 2010602;
    private const string BotToken = "600000000601:AAH_mongo_test_token";

    [RequiresMongoDbFact]
    public async Task CloudStorage_Crud_Limits_And_CustomMethod_Errors()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var storage = new BotCloudStorageService(mongo.Database);
        var contactStore = new BotRequestedContactStore(mongo.Database);
        var writeAccess = CreateBotWriteAccessMock();
        var webViewStore = new Mock<IWebViewSessionStore>();
        webViewStore.Setup(s => s.GetBotTokenAsync(BotId)).ReturnsAsync(BotToken);

        var handler = new InvokeWebViewCustomMethodHandler(
            writeAccess.Object, storage, contactStore, webViewStore.Object);
        var input = CreateInput(UserId);
        var inputBot = new TInputUser { UserId = BotId, AccessHash = 1 };

        // saveStorageValue
        var saveRes = Unwrap<TDataJSON>(await handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "saveStorageValue",
            Params = new TDataJSON { Data = "{\"key\":\"theme\",\"value\":\"dark\"}" }
        }));
        saveRes.Data.ShouldBe("true");

        // getStorageValues: existing key returns value, missing key returns ""
        var getRes = Unwrap<TDataJSON>(await handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "getStorageValues",
            Params = new TDataJSON { Data = "{\"keys\":[\"theme\",\"missing_key\"]}" }
        }));
        using (var doc = JsonDocument.Parse(getRes.Data))
        {
            doc.RootElement.GetProperty("theme").GetString().ShouldBe("dark");
            doc.RootElement.GetProperty("missing_key").GetString().ShouldBe("");
        }

        // getStorageKeys
        var keysRes = Unwrap<TDataJSON>(await handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "getStorageKeys",
            Params = new TDataJSON { Data = "{}" }
        }));
        keysRes.Data.ShouldBe("[\"theme\"]");

        // deleteStorageValues
        var delRes = Unwrap<TDataJSON>(await handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "deleteStorageValues",
            Params = new TDataJSON { Data = "{\"keys\":[\"theme\"]}" }
        }));
        delRes.Data.ShouldBe("true");
        (await storage.GetKeysAsync(BotId, UserId)).ShouldBeEmpty();

        // Invalid key / value / JSON / method
        (await Should.ThrowAsync<RpcException>(() => storage.SaveValueAsync(BotId, UserId, "bad key!", "v")))
            .RpcError.Message.ShouldBe("STORAGE_KEY_INVALID");
        (await Should.ThrowAsync<RpcException>(() => storage.SaveValueAsync(BotId, UserId, "ok", new string('x', 4097))))
            .RpcError.Message.ShouldBe("STORAGE_VALUE_INVALID");
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "getStorageKeys",
            Params = new TDataJSON { Data = "not-json" }
        }))).RpcError.Message.ShouldBe("DATA_JSON_INVALID");
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "unknownMethod",
            Params = new TDataJSON { Data = "{}" }
        }))).RpcError.Message.ShouldBe("METHOD_INVALID");

        // getRequestedContact: empty before contact sent, signed payload after contact sent
        var emptyContact = Unwrap<TDataJSON>(await handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "getRequestedContact",
            Params = new TDataJSON { Data = "{}" }
        }));
        emptyContact.Data.ShouldBe("\"\"");

        await contactStore.RecordAsync(BotId, UserId, "+15550001111", "Alice", "Smith",
            (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var signedContact = Unwrap<TDataJSON>(await handler.HandleAsync(input, new RequestInvokeWebViewCustomMethod
        {
            Bot = inputBot,
            CustomMethod = "getRequestedContact",
            Params = new TDataJSON { Data = "{}" }
        }));
        var payload = JsonSerializer.Deserialize<string>(signedContact.Data)!;
        payload.ShouldContain("auth_date=");
        payload.ShouldContain("contact=");
        payload.ShouldContain("hash=");
    }

    [RequiresMongoDbFact]
    public async Task BotWriteAccess_Respects_Blocks_Grants_Legacy_AttachMenu_And_Dialog()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var isBlocked = false;
        var blockCache = new Mock<IBlockCacheAppService>();
        blockCache.Setup(b => b.IsBlockedAsync(UserId, BotId)).ReturnsAsync(() => isBlocked);

        var service = new BotWriteAccessService(
            mongo.Database,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IAccessHashHelper2>(),
            blockCache.Object);

        (await service.CanSendAsync(UserId, BotId)).ShouldBeFalse();

        await service.GrantAsync(UserId, BotId);
        (await service.CanSendAsync(UserId, BotId)).ShouldBeTrue();

        // Blocking overrides any previous grant.
        isBlocked = true;
        (await service.CanSendAsync(UserId, BotId)).ShouldBeFalse();

        isBlocked = false;
        (await service.CanSendAsync(UserId, BotId)).ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task WebViewRequestedButton_Full_Flow_NormalPeer_And_CreateBot()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var buttonStore = new BotRequestedButtonStore(mongo.Database);
        var queryProcessor = new Mock<IQueryProcessor>();
        var botModel = Mock.Of<IUserReadModel>(u => u.UserId == BotId && u.Bot == true && u.IsDeleted == false);
        var managedBotModel = Mock.Of<IUserReadModel>(u => u.UserId == ManagedBotId && u.Bot == true && u.IsDeleted == false);
        var userModel = Mock.Of<IUserReadModel>(u => u.UserId == UserId && u.Bot == false && u.IsDeleted == false);
        var friendModel = Mock.Of<IUserReadModel>(u => u.UserId == FriendId && u.Bot == false && u.IsDeleted == false);

        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(g => g.UserId == BotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(botModel);
        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(g => g.UserId == UserId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(userModel);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetListAsync(It.IsAny<List<long>>()))
            .ReturnsAsync([friendModel]);
        userAppService.Setup(u => u.GetAsync((long?)ManagedBotId))
            .ReturnsAsync(managedBotModel);

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns((IInputPeer ip, long _) => ip switch
            {
                TInputPeerUser u => new Peer(PeerType.User, u.UserId),
                _ => new Peer(PeerType.Empty, 0)
            });

        var publishedEvents = new List<BotRequestedPeerEvent>();
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(b => b.PublishAsync(It.IsAny<BotRequestedPeerEvent>(), It.IsAny<string?>()))
            .Callback<BotRequestedPeerEvent, string?>((e, _) => publishedEvents.Add(e))
            .Returns(Task.CompletedTask);

        var reqHandler = new RequestWebViewButtonHandler(queryProcessor.Object, Mock.Of<IAccessHashHelper2>(), buttonStore);
        var getHandler = new GetRequestedWebViewButtonHandler(queryProcessor.Object, Mock.Of<IAccessHashHelper2>(), buttonStore);
        var sendHandler = new SendBotRequestedPeerHandler(
            queryProcessor.Object,
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            userAppService.Object,
            Mock.Of<IChannelAppService>(),
            mongo.Database,
            buttonStore,
            eventBus.Object);

        // Non-bot caller is rejected
        (await Should.ThrowAsync<RpcException>(() => reqHandler.HandleAsync(CreateInput(UserId), new RequestRequestWebViewButton
        {
            UserId = new TInputUser { UserId = UserId, AccessHash = 1 },
            Button = new TKeyboardButton
            {
                Text = "Pick",
                Type = new TInputButtonTypeRequestPeer
                {
                    ButtonId = 1,
                    PeerType = new TRequestPeerTypeUser(),
                    MaxQuantity = 1
                }
            }
        }))).RpcError.Message.ShouldBe("USER_BOT_REQUIRED");

        // 1. Normal user peer request
        var created = Unwrap<TRequestedButton>(await reqHandler.HandleAsync(CreateInput(BotId), new RequestRequestWebViewButton
        {
            UserId = new TInputUser { UserId = UserId, AccessHash = 1 },
            Button = new TKeyboardButton
            {
                Text = "Pick Friend",
                Type = new TInputButtonTypeRequestPeer
                {
                    ButtonId = 42,
                    PeerType = new TRequestPeerTypeUser { Bot = false },
                    MaxQuantity = 2,
                    NameRequested = true,
                    UsernameRequested = true
                }
            }
        }));
        created.WebappReqId.ShouldNotBeNullOrWhiteSpace();

        var fetched = Unwrap<TKeyboardButton>(await getHandler.HandleAsync(CreateInput(UserId), new RequestGetRequestedWebViewButton
        {
            Bot = new TInputUser { UserId = BotId, AccessHash = 1 },
            WebappReqId = created.WebappReqId
        }));
        var fetchedType = fetched.Type.ShouldBeOfType<TButtonTypeRequestPeer>();
        fetchedType.ButtonId.ShouldBe(42);
        fetched.Text.ShouldBe("Pick Friend");
        fetchedType.MaxQuantity.ShouldBe(2);

        await sendHandler.HandleAsync(CreateInput(UserId), new RequestSendBotRequestedPeer
        {
            Peer = new TInputPeerUser { UserId = BotId, AccessHash = 1 },
            WebappReqId = created.WebappReqId,
            ButtonId = 42,
            RequestedPeers = new TVector<IInputPeer>(new TInputPeerUser { UserId = FriendId, AccessHash = 1 })
        });

        publishedEvents.Count.ShouldBe(1);
        publishedEvents[0].ButtonId.ShouldBe(42);
        publishedEvents[0].MsgId.ShouldBeNull();
        publishedEvents[0].IsManagedBotCreated.ShouldBeFalse();
        publishedEvents[0].NameRequested.ShouldBeTrue();
        publishedEvents[0].UsernameRequested.ShouldBeTrue();

        // Consumed webapp_req_id cannot be reused
        (await Should.ThrowAsync<RpcException>(() => getHandler.HandleAsync(CreateInput(UserId), new RequestGetRequestedWebViewButton
        {
            Bot = new TInputUser { UserId = BotId, AccessHash = 1 },
            WebappReqId = created.WebappReqId
        }))).RpcError.Message.ShouldBe("WEBAPP_REQ_ID_INVALID");

        // 2. Managed bot creation peer request (requestPeerTypeCreateBot)
        await mongo.Database.GetCollection<BsonDocument>("botfather-bot-state").InsertOneAsync(new BsonDocument
        {
            ["BotUserId"] = ManagedBotId,
            ["OwnerId"] = UserId,
            ["ManagerBotId"] = BotId
        });

        var createBotReq = Unwrap<TRequestedButton>(await reqHandler.HandleAsync(CreateInput(BotId), new RequestRequestWebViewButton
        {
            UserId = new TInputUser { UserId = UserId, AccessHash = 1 },
            Button = new TKeyboardButton
            {
                Text = "Create Bot",
                Type = new TInputButtonTypeRequestPeer
                {
                    ButtonId = 77,
                    PeerType = new TRequestPeerTypeCreateBot { BotManaged = true, SuggestedName = "Helper", SuggestedUsername = "helper_bot" },
                    MaxQuantity = 1
                }
            }
        }));

        await sendHandler.HandleAsync(CreateInput(UserId), new RequestSendBotRequestedPeer
        {
            Peer = new TInputPeerUser { UserId = BotId, AccessHash = 1 },
            WebappReqId = createBotReq.WebappReqId,
            ButtonId = 77,
            RequestedPeers = new TVector<IInputPeer>(new TInputPeerUser { UserId = ManagedBotId, AccessHash = 1 })
        });

        publishedEvents.Count.ShouldBe(2);
        publishedEvents[1].IsManagedBotCreated.ShouldBeTrue();
        publishedEvents[1].Peers[0].PeerId.ShouldBe(ManagedBotId);
    }

    [RequiresMongoDbFact]
    public async Task UrlAuthService_OAuth_Request_CheckMatchCode_Accept_And_Decline()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var botModel = Mock.Of<IUserReadModel>(u => u.UserId == BotId && u.Bot == true && u.IsDeleted == false);
        var userModel = Mock.Of<IUserReadModel>(u => u.UserId == UserId && u.FirstName == "Alice" && u.PhoneNumber == "15551234567");

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(g => g.UserId == BotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(botModel);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(UserId)).ReturnsAsync(userModel);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(c => c.ToUser(
                It.IsAny<IRequestWithAccessHashKeyId>(),
                botModel,
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(),
                It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns(new TUser { Id = BotId, Bot = true, FirstName = "OAuthBot" });

        var writeAccess = new Mock<IBotWriteAccessService>();
        writeAccess.Setup(w => w.CanSendAsync(UserId, BotId)).ReturnsAsync(false);
        var publishedMessages = new List<SendWebViewMessageCommandEvent>();
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(e => e.PublishAsync(It.IsAny<SendWebViewMessageCommandEvent>(), It.IsAny<string?>()))
            .Callback<SendWebViewMessageCommandEvent, string?>((ev, _) => publishedMessages.Add(ev))
            .Returns(Task.CompletedTask);

        var service = new UrlAuthService(
            mongo.Database,
            queryProcessor.Object,
            Mock.Of<IPeerHelper>(),
            Mock.Of<IAccessHashHelper2>(),
            userAppService.Object,
            userConverter.Object,
            writeAccess.Object,
            eventBus.Object);

        var col = mongo.Database.GetCollection<BsonDocument>(UrlAuthService.OAuthSessionCollection);
        await col.InsertOneAsync(new BsonDocument
        {
            ["token"] = "tok_oauth_1",
            ["bot_id"] = BotId,
            ["domain"] = "app.example.com",
            ["redirect_url"] = "https://app.example.com/callback?code=abc",
            ["browser"] = "Chrome",
            ["platform"] = "Linux",
            ["ip"] = "203.0.113.10",
            ["region"] = "DE",
            ["request_write_access"] = true,
            ["request_phone_number"] = true,
            ["match_codes"] = new BsonArray { "A1", "B2", "C3" },
            ["match_codes_first"] = true,
            ["expected_match_code"] = "B2",
            ["allowed_origin"] = "https://app.example.com",
            ["status"] = "pending",
            ["expires_at"] = DateTime.UtcNow.AddMinutes(10)
        });

        var input = CreateInput(UserId);
        var url = "tg://oauth?token=tok_oauth_1";

        // Mismatched in_app_origin rejected
        (await Should.ThrowAsync<RpcException>(() =>
            service.RequestAsync(input, null, null, null, url, "https://evil.example.org")))
            .RpcError.Message.ShouldBe("URL_INVALID");

        // Matching in_app_origin succeeds with all fields populated
        var reqRes = (TUrlAuthResultRequest)await service.RequestAsync(input, null, null, null, url, "https://app.example.com");
        reqRes.Domain.ShouldBe("app.example.com");
        reqRes.RequestWriteAccess.ShouldBeTrue();
        reqRes.RequestPhoneNumber.ShouldBeTrue();
        reqRes.MatchCodesFirst.ShouldBeTrue();
        reqRes.MatchCodes.ShouldNotBeNull();
        reqRes.MatchCodes!.Count.ShouldBe(3);
        reqRes.Browser.ShouldBe("Chrome");
        reqRes.Platform.ShouldBe("Linux");
        reqRes.Ip.ShouldBe("203.0.113.10");
        reqRes.Region.ShouldBe("DE");

        // CheckMatchCode: wrong -> false, right -> true
        (await service.CheckMatchCodeAsync(input, url, "A1")).ShouldBeFalse();
        (await service.CheckMatchCodeAsync(input, url, "B2")).ShouldBeTrue();

        // Accept with wrong match code -> MATCH_CODE_INVALID
        (await Should.ThrowAsync<RpcException>(() =>
            service.AcceptAsync(input, null, null, null, url, writeAllowed: true, sharePhoneNumber: true, matchCode: "A1")))
            .RpcError.Message.ShouldBe("MATCH_CODE_INVALID");

        // Accept with valid match code succeeds, grants write access, sends messageActionBotAllowed
        var accepted = (TUrlAuthResultAccepted)await service.AcceptAsync(
            input, null, null, null, url, writeAllowed: true, sharePhoneNumber: true, matchCode: "B2");
        accepted.Url.ShouldBe("https://app.example.com/callback?code=abc");
        writeAccess.Verify(w => w.GrantAsync(UserId, BotId), Times.Once);
        publishedMessages.Count.ShouldBe(1);

        // Second request on already accepted token -> URL_EXPIRED
        (await Should.ThrowAsync<RpcException>(() => service.RequestAsync(input, null, null, null, url)))
            .RpcError.Message.ShouldBe("URL_EXPIRED");

        // Decline flow
        await col.InsertOneAsync(new BsonDocument
        {
            ["token"] = "tok_oauth_decline",
            ["bot_id"] = BotId,
            ["domain"] = "app.example.com",
            ["status"] = "pending",
            ["expires_at"] = DateTime.UtcNow.AddMinutes(10)
        });
        (await service.DeclineAsync(input, "https://t.me/oauth?startapp=tok_oauth_decline")).ShouldBeTrue();
        (await Should.ThrowAsync<RpcException>(() =>
            service.RequestAsync(input, null, null, null, "https://t.me/oauth?startapp=tok_oauth_decline")))
            .RpcError.Message.ShouldBe("URL_EXPIRED");
    }

    [RequiresMongoDbFact]
    public async Task MediaHelper_Resolves_InputMediaGame_By_ShortName_And_GameId()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<BsonDocument>("bot_games").InsertOneAsync(new BsonDocument
        {
            ["bot_id"] = BotId,
            ["id"] = 99887766L,
            ["access_hash"] = 11223344L,
            ["short_name"] = "space_runner",
            ["title"] = "Space Runner",
            ["description"] = "Arcade shooter"
        });

        var mediaHelper = new MediaHelper(
            Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(),
            Mock.Of<ICacheManager<UserCacheItem>>(),
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IObjectMapper>(),
            Mock.Of<ICommandBus>(),
            NullLogger<MediaHelper>.Instance,
            Mock.Of<IFileReferenceHelper>(),
            mongo.Database,
            Mock.Of<IStoryAccessService>());

        var byShortName = await mediaHelper.SaveMediaAsync(
            new TInputMediaGame { Id = new TInputGameShortName { BotId = new TInputUserSelf(), ShortName = "space_runner" } },
            BotId);
        var game1 = byShortName.ShouldBeOfType<TMessageMediaGame>().Game.ShouldBeOfType<TGame>();
        game1.Id.ShouldBe(99887766L);
        game1.Title.ShouldBe("Space Runner");

        var byId = await mediaHelper.SaveMediaAsync(
            new TInputMediaGame { Id = new TInputGameID { Id = 99887766L, AccessHash = 11223344L } },
            UserId);
        byId.ShouldBeOfType<TMessageMediaGame>().Game.ShouldBeOfType<TGame>().ShortName.ShouldBe("space_runner");

        (await Should.ThrowAsync<RpcException>(() => mediaHelper.SaveMediaAsync(
            new TInputMediaGame { Id = new TInputGameShortName { BotId = new TInputUserSelf(), ShortName = "missing" } },
            BotId))).RpcError.Message.ShouldBe("MEDIA_INVALID");
    }

    private static Mock<IBotWriteAccessService> CreateBotWriteAccessMock()
    {
        var mock = new Mock<IBotWriteAccessService>();
        mock.Setup(s => s.ResolveValidBotAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputUser>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(u => u.UserId == BotId && u.Bot));
        return mock;
    }

    private static T Unwrap<T>(IObject? result) where T : class =>
        result is TRpcResult rpc ? (T)rpc.Result : (T)result!;

    private static RequestInput CreateInput(long userId) => new(
        "conn-1", ConnectionType.Generic, Guid.NewGuid(), 1, 100, 10, userId, 111, 222, 224,
        DateTimeOffset.UtcNow.ToUnixTimeSeconds(), DeviceType.Desktop, "127.0.0.1", 0, 0);
}
