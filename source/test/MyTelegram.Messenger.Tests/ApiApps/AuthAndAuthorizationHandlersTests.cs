using System.Reflection;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.ApiApps;
using MyTelegram.Converters.Services.Interfaces;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.AppCode;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.EventBus;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Passkey;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Auth;
using MyTelegram.Services.ApiApps;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.ApiApps;

public class AuthAndAuthorizationHandlersTests
{
    [Fact]
    public async Task InitConnectionHandler_rejects_invalid_api_id_and_empty_app_version()
    {
        var handlerHelper = new Mock<IHandlerHelper>();
        var apiAppService = new Mock<IApiAppService>();
        apiAppService
            .Setup(x => x.ValidateConnectionApiIdAsync(0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RpcException(RpcErrors.RpcErrors400.ConnectionApiIdInvalid));
        apiAppService
            .Setup(x => x.ValidateConnectionApiIdAsync(4, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiAppSummary(4, "hash", 0, "Testgram Android", "testgram android", "android", true, true, false, false));

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.InitConnectionHandler",
            handlerHelper.Object, apiAppService.Object);

        var badApi = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, CreateInput(), new RequestInitConnection { ApiId = 0, AppVersion = "1.0" }));
        badApi.RpcError.Message.ShouldBe("CONNECTION_API_ID_INVALID");

        var emptyVer = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, CreateInput(), new RequestInitConnection { ApiId = 4, AppVersion = "" }));
        emptyVer.RpcError.Message.ShouldBe("CONNECTION_APP_VERSION_EMPTY");
    }

    [Fact]
    public async Task InitPasskeyLoginHandler_and_ExportLoginTokenHandler_and_ImportBotAuthorizationHandler_reject_invalid_api_id()
    {
        var apiAppService = new Mock<IApiAppService>();
        apiAppService
            .Setup(x => x.ValidateAuthAppAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RpcException(RpcErrors.RpcErrors400.ApiIdInvalid));

        var passkeyHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.InitPasskeyLoginHandler",
            new Mock<IPasskeyService>().Object, apiAppService.Object);
        var ex1 = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(passkeyHandler, CreateInput(), new RequestInitPasskeyLogin { ApiId = 123, ApiHash = "bad" }));
        ex1.RpcError.Message.ShouldBe("API_ID_INVALID");

        var exportHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ExportLoginTokenHandler",
            new Mock<ILoginTokenStore>().Object,
            new Mock<ITwoFactorService>().Object,
            new Mock<ICommandBus>().Object,
            new Mock<IRandomHelper>().Object,
            new Mock<IEventBus>().Object,
            new Mock<IUserAppService>().Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IPhotoAppService>().Object,
            apiAppService.Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            null);
        var ex2 = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(exportHandler, CreateInput(), new RequestExportLoginToken { ApiId = 123, ApiHash = "bad", ExceptIds = [] }));
        ex2.RpcError.Message.ShouldBe("API_ID_INVALID");

        var botHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.ImportBotAuthorizationHandler",
            new Mock<IEventBus>().Object,
            new Mock<IUserAppService>().Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IPhotoAppService>().Object,
            new Mock<IMongoDatabase>().Object,
            apiAppService.Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>());
        var ex3 = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(botHandler, CreateInput(), new RequestImportBotAuthorization { ApiId = 123, ApiHash = "bad", BotAuthToken = "1:abc" }));
        ex3.RpcError.Message.ShouldBe("API_ID_INVALID");
    }

    [Fact]
    public async Task SendCodeHandler_passes_requireSignUpPermission_based_on_user_existence()
    {
        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.IsAny<GetUserByPhoneNumberQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IUserReadModel?)null);

        var apiAppService = new Mock<IApiAppService>();
        apiAppService
            .Setup(x => x.ValidateAuthAppAsync(10000001, "validhash", true, true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RpcException(RpcErrors.RpcErrors400.PhoneNumberAppSignupForbidden));

        var opts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        opts.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions
        {
            CheckPhoneNumberFormat = false,
            VerificationCodeExpirationSeconds = 300
        });

        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Auth.SendCodeHandler",
            new Mock<ICommandBus>().Object,
            new Mock<IPeerHelper>().Object,
            opts.Object,
            queryProcessor.Object,
            new Mock<ICacheManager<FutureAuthTokenCacheItem>>().Object,
            new Mock<IHashHelper>().Object,
            new Mock<ICountryHelper>().Object,
            new Mock<ICacheHelper<long, long>>().Object,
            new Mock<IScheduleAppService>().Object,
            new Mock<ILayeredService<IAuthorizationConverter>>().Object,
            new Mock<IUserConverterService>().Object,
            new Mock<IVerificationCodeGenerator>().Object,
            new Mock<IEventBus>().Object,
            apiAppService.Object,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            null);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, CreateInput(), new RequestSendCode
            {
                PhoneNumber = "+12232143379",
                ApiId = 10000001,
                ApiHash = "validhash",
                Settings = new TCodeSettings()
            }));

        ex.RpcError.ErrorCode.ShouldBe(400);
        ex.RpcError.Message.ShouldBe("PHONE_NUMBER_APP_SIGNUP_FORBIDDEN");
    }

    [RequiresMongoDbFact]
    public async Task Phone_login_requires_a_fresh_key_before_sending_a_code_for_another_account()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var guard = new AuthKeyBindingGuard(mongo.Database);
        const long owner = 2010001, target = 2010002;
        var input = CreateInput(owner);
        var fresh = CreateInput() with { PermAuthKeyId = 201 };
        var keys = mongo.Database.GetCollection<MongoDB.Bson.BsonDocument>("eventflow-authkeyreadmodel");
        await keys.InsertManyAsync([
            new() { ["AuthKeyId"] = input.PermAuthKeyId, ["UserId"] = owner, ["IsActive"] = true },
            new() { ["AuthKeyId"] = fresh.PermAuthKeyId, ["UserId"] = 0L, ["IsActive"] = true }
        ]);
        await guard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, owner);

        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUserByPhoneNumberQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(u => u.UserId == target));
        var commands = new Mock<ICommandBus>();
        var generator = new Mock<IVerificationCodeGenerator>();
        generator.Setup(g => g.Generate()).Returns("12345");
        var handler = new MyTelegram.Messenger.Handlers.LatestLayer.Auth.SendCodeHandler(
            commands.Object, Mock.Of<IPeerHelper>(),
            Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(o => o.CurrentValue == new MyTelegramMessengerServerOptions()),
            queries.Object, Mock.Of<ICacheManager<FutureAuthTokenCacheItem>>(), Mock.Of<IHashHelper>(),
            Mock.Of<ICountryHelper>(), Mock.Of<ICacheHelper<long, long>>(), Mock.Of<IScheduleAppService>(),
            Mock.Of<ILayeredService<IAuthorizationConverter>>(), Mock.Of<IUserConverterService>(),
            generator.Object, Mock.Of<IEventBus>(), Mock.Of<IApiAppService>(), guard);
        var request = new RequestSendCode
        {
            PhoneNumber = "+12025550111", ApiId = 4, ApiHash = "hash", Settings = new TCodeSettings()
        };

        var error = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, input, request));
        error.RpcError.ShouldBe(RpcErrors.RpcErrors406.AuthKeyDuplicated);
        generator.Verify(g => g.Generate(), Times.Never);
        commands.Verify(c => c.PublishAsync(It.IsAny<CreateAppCodeCommand>(),
            It.IsAny<CancellationToken>()), Times.Never);
        await guard.EnsureActiveAsync(input.PermAuthKeyId, owner);
        await guard.EnsurePhoneLoginAsync(input.PermAuthKeyId, owner);
        var bindingError = await Should.ThrowAsync<RpcException>(() =>
            guard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, target));
        bindingError.RpcError.ShouldBe(RpcErrors.RpcErrors401.AuthKeyUnregistered);

        await InvokeAsync(handler, fresh, request);
        commands.Verify(c => c.PublishAsync(It.Is<CreateAppCodeCommand>(cmd => cmd.UserId == target),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void DeviceAggregate_preserves_incoming_parameters_even_when_state_parameters_are_null()
    {
        var agg = new DeviceAggregate(DeviceId.Create(12345));
        agg.CreateDevice(
            permAuthKeyId: 12345,
            tempAuthKeyId: 67890,
            userId: 2010001,
            apiId: 10000001,
            appName: "My Custom App",
            appVersion: "1.0",
            officialApp: false,
            passwordPending: false,
            deviceModel: "Linux PC",
            platform: "desktop",
            systemVersion: "6.0",
            systemLangCode: "ru",
            langPack: "",
            langCode: "ru",
            ip: "127.0.0.1",
            layer: 222,
            parameters: new Dictionary<string, string> { ["tz_offset"] = "18000" });

        var evt = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<DeviceCreatedEvent>().Single();
        evt.Parameters.ShouldNotBeNull();
        evt.Parameters["tz_offset"].ShouldBe("18000");
        evt.AppName.ShouldBe("My Custom App");
        evt.OfficialApp.ShouldBeFalse();
    }

    [Fact]
    public void AuthorizationConverter_zeros_hash_for_current_session_and_enriches_from_ApiAppLookup()
    {
        var mapper = new Mock<IObjectMapper>();
        mapper
            .Setup(x => x.Map<IDeviceReadModel, Schema.TAuthorization>(It.IsAny<IDeviceReadModel>()))
            .Returns((IDeviceReadModel src) => new Schema.TAuthorization
            {
                Hash = src.Hash,
                ApiId = src.ApiId,
                AppName = src.AppName,
                AppVersion = src.AppVersion,
                OfficialApp = src.OfficialApp,
                Platform = src.Platform,
                DeviceModel = src.DeviceModel,
                SystemVersion = src.SystemVersion,
                Ip = src.Ip
            });

        var locResolver = new Mock<ISessionLocationResolver>();
        locResolver.Setup(x => x.Resolve(It.IsAny<IDeviceReadModel>())).Returns(new SessionLocation("Russia", "Moscow"));

        var lookup = new Mock<IApiAppLookup>();
        ApiAppSummary? summary = new(10000001, "hash", 2010001, "My Telethon App", "mytelethon", "bot", false, false, false, false);
        lookup.Setup(x => x.TryGetCached(10000001, out summary)).Returns(true);

        var converterType = typeof(MyTelegram.Converters.TLObjects.LatestLayer.AuthorizationConverter);
        var converter = (IAuthorizationConverter)Activator.CreateInstance(converterType, mapper.Object, locResolver.Object, lookup.Object)!;

        var device = new Mock<IDeviceReadModel>();
        device.Setup(x => x.PermAuthKeyId).Returns(999L);
        device.Setup(x => x.Hash).Returns(123456789L);
        device.Setup(x => x.ApiId).Returns(10000001);
        device.Setup(x => x.AppName).Returns("1.43.2"); // legacy buggy value in DB
        device.Setup(x => x.AppVersion).Returns("1.43.2");
        device.Setup(x => x.OfficialApp).Returns(true); // legacy buggy value in DB
        device.Setup(x => x.Platform).Returns(string.Empty);
        device.Setup(x => x.LangPack).Returns(string.Empty);

        var current = (Schema.TAuthorization)converter.ToAuthorization(device.Object, selfPermAuthKeyId: 999L);
        current.Current.ShouldBeTrue();
        current.Hash.ShouldBe(0L);
        current.AppName.ShouldBe("My Telethon App");
        current.OfficialApp.ShouldBeFalse();
        current.Platform.ShouldBe("bot");

        var other = (Schema.TAuthorization)converter.ToAuthorization(device.Object, selfPermAuthKeyId: 111L);
        other.Current.ShouldBeFalse();
        other.Hash.ShouldBe(123456789L);
    }

    [RequiresMongoDbFact]
    public async Task SetAuthorizationTTL_and_GetAuthorizations_persist_ttl_and_reject_invalid_days()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var ttlStore = new AuthorizationTtlStore(mongo.Database);

        // Default is 180 (never 0)
        (await ttlStore.GetTtlDaysAsync(2010001)).ShouldBe(180);

        var setHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SetAuthorizationTTLHandler", ttlStore);
        var badLow = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(setHandler, CreateInput(userId: 2010001), new RequestSetAuthorizationTTL { AuthorizationTtlDays = 0 }));
        badLow.RpcError.Message.ShouldBe("TTL_DAYS_INVALID");

        var badHigh = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(setHandler, CreateInput(userId: 2010001), new RequestSetAuthorizationTTL { AuthorizationTtlDays = 400 }));
        badHigh.RpcError.Message.ShouldBe("TTL_DAYS_INVALID");

        var ok = await InvokeAsync(setHandler, CreateInput(userId: 2010001), new RequestSetAuthorizationTTL { AuthorizationTtlDays = 90 });
        ((TRpcResult)ok).Result.ShouldBeOfType<TBoolTrue>();
        (await ttlStore.GetTtlDaysAsync(2010001)).ShouldBe(90);

        // ResetAuthorization throws HASH_INVALID when hash does not exist
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetDeviceByHashQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IDeviceReadModel?)null);

        var resetHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetAuthorizationHandler",
            new Mock<ICommandBus>().Object,
            qp.Object,
            new Mock<IObjectMessageSender>().Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetAuthorizationHandler>.Instance,
            new Mock<IEventBus>().Object,
            null,
            null);

        var hashEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(resetHandler, CreateInput(userId: 2010001), new RequestResetAuthorization { Hash = 777777L }));
        hashEx.RpcError.Message.ShouldBe("HASH_INVALID");
    }

    [Theory]
    [InlineData(2010001, 301, true, 777, true)]
    [InlineData(2010002, 301, true, 777, false)]
    [InlineData(2010001, 200, true, 777, false)]
    [InlineData(2010001, 301, false, 777, false)]
    [InlineData(2010001, 0, true, 777, false)]
    [InlineData(2010001, 301, true, 0, false)]
    public async Task ResetAuthorization_revokes_only_another_active_session_of_the_caller(
        long owner, long key, bool active, long hash, bool allowed)
    {
        var input = CreateInput(2010001);
        var device = Mock.Of<IDeviceReadModel>(d => d.UserId == owner && d.PermAuthKeyId == key &&
                                                    d.IsActive == active && d.Hash == hash);
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(x => x.ProcessAsync(new GetDeviceByHashQuery(input.UserId, hash), It.IsAny<CancellationToken>()))
            .ReturnsAsync(device);
        var commands = new Mock<ICommandBus>();
        var events = new Mock<IEventBus>();
        var handler = new MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetAuthorizationHandler(
            commands.Object, qp.Object, new Mock<IObjectMessageSender>().Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetAuthorizationHandler>.Instance,
            events.Object);
        var request = new RequestResetAuthorization { Hash = hash };
        if (!allowed)
        {
            var error = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, input, request));
            error.RpcError.Message.ShouldBe("HASH_INVALID");
            events.Verify(x => x.PublishAsync(It.IsAny<SessionRevokedEvent>(), It.IsAny<string?>()), Times.Never);
            commands.Verify(x => x.PublishAsync(It.IsAny<UnRegisterDeviceForAuthKeyCommand>(),
                It.IsAny<CancellationToken>()), Times.Never);
            return;
        }

        ((TRpcResult)await InvokeAsync(handler, input, request)).Result.ShouldBeOfType<TBoolTrue>();
        events.Verify(x => x.PublishAsync(It.Is<SessionRevokedEvent>(e =>
            e.UserId == input.UserId && e.PermAuthKeyId == input.PermAuthKeyId &&
            e.RevokedPermAuthKeyIdList.Count == 1 && e.RevokedPermAuthKeyIdList[0] == key),
            It.IsAny<string?>()), Times.Once);
        commands.Verify(x => x.PublishAsync(It.Is<UnRegisterDeviceForAuthKeyCommand>(c => c.PermAuthKeyId == key),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private static RequestInput CreateInput(long userId = 0) => new(
        ConnectionId: "conn-1",
        ConnectionType: default,
        RequestId: Guid.NewGuid(),
        ObjectId: 0u,
        ReqMsgId: 1L,
        SeqNumber: 0,
        UserId: userId,
        AuthKeyId: 100L,
        PermAuthKeyId: 200L,
        Layer: 222,
        Date: 1700000000L,
        DeviceType: default,
        ClientIp: "127.0.0.1",
        SessionId: 1L,
        AccessHashKeyId: 300L);

    private static object CreateMessengerHandler(string fullTypeName, params object?[] args)
    {
        var type = typeof(MyTelegramMessengerServerOptions).Assembly.GetType(fullTypeName, throwOnError: true)!;
        return Activator.CreateInstance(type, args)!;
    }

    private static async Task<IObject> InvokeAsync(object handler, IRequestInput input, IObject request)
    {
        var method = handler.GetType().GetMethod("HandleAsync", [typeof(IRequestInput), typeof(IObject)])!;
        var task = (Task<IObject>)method.Invoke(handler, [input, request])!;
        return await task;
    }
}
