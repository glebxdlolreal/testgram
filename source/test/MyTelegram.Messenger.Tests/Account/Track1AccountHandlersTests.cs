using System.Reflection;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Converters.Services.Impl;
using MyTelegram.Converters.Services.Interfaces;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.AppCode;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.Domain.Aggregates.PeerNotifySetting;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Domain.Extensions;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.AccountSettings;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Notifications;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Messenger.Tests.TwoFactor;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.Account;

/// <summary>
/// Comprehensive unit tests for Track 1 Deliverable 3 (Account stubs, sessions, notify settings,
/// media settings, web authorizations, phone verification, freshness, privacy, reactions notify,
/// monoforum paid-messages exception, restricted status emojis hash, and SessionLocationResolver).
/// </summary>
public class Track1AccountHandlersTests(MongoFixture fixture) : IClassFixture<MongoFixture>
{
    private const long TestUserId = 2070001L;

    [Fact]
    public async Task ChangeAuthorizationSettings_DevicePolicy_ActivityTracker_And_AuthorizationConverter()
    {
        // 1. DeviceAggregate -> DeviceReadModel -> AuthorizationConverter
        var devId = DeviceId.Create(5001L);
        var agg = new DeviceAggregate(devId);
        agg.CreateDevice(5001L, 6001L, TestUserId, 1, "App", "1.0", true, false, "Phone", "ios",
            "18.0", "en", "", "en", "1.2.3.4", 224, null);
        agg.UpdateAuthorizationSettings(confirmed: true, encryptedRequestsDisabled: true, callRequestsDisabled: true);
        agg.UpdateDeviceDateActive(1750000123);

        var events = agg.UncommittedEvents.Select(x => x.AggregateEvent).ToList();
        var rm = new DeviceReadModel();
        await rm.ApplyAsync(null!, WrapDevice(devId, events.OfType<DeviceCreatedEvent>().Single(), 1), CancellationToken.None);
        await rm.ApplyAsync(null!, WrapDevice(devId, events.OfType<DeviceAuthorizationSettingsUpdatedEvent>().Single(), 2), CancellationToken.None);
        await rm.ApplyAsync(null!, WrapDevice(devId, events.OfType<DeviceDateActiveUpdatedEvent>().Single(), 3), CancellationToken.None);

        rm.Confirmed.ShouldBeTrue();
        rm.EncryptedRequestsDisabled.ShouldBeTrue();
        rm.CallRequestsDisabled.ShouldBeTrue();
        rm.DateActive.ShouldBe(1750000123);

        var mapper = new Mock<IObjectMapper>();
        mapper.Setup(x => x.Map<IDeviceReadModel, Schema.TAuthorization>(It.IsAny<IDeviceReadModel>()))
            .Returns((IDeviceReadModel d) => new Schema.TAuthorization { Hash = d.Hash, DateCreated = d.DateCreated });
        var loc = new Mock<ISessionLocationResolver>();
        loc.Setup(x => x.Resolve(It.IsAny<IDeviceReadModel>())).Returns(new SessionLocation("US", "NY"));
        var converter = (IAuthorizationConverter)Activator.CreateInstance(
            typeof(MyTelegram.Converters.TLObjects.LatestLayer.AuthorizationConverter),
            mapper.Object, loc.Object, null)!;

        var tlAuth = (Schema.TAuthorization)converter.ToAuthorization(rm, selfPermAuthKeyId: 9999L);
        tlAuth.EncryptedRequestsDisabled.ShouldBeTrue();
        tlAuth.CallRequestsDisabled.ShouldBeTrue();
        tlAuth.DateActive.ShouldBe(1750000123);
        tlAuth.Unconfirmed.ShouldBeFalse(); // Confirmed == true

        // 2. ChangeAuthorizationSettingsHandler publishes UpdateAuthorizationSettingsCommand
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetDeviceByHashQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rm);
        var cmdBus = new Mock<ICommandBus>();
        var changeHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ChangeAuthorizationSettingsHandler",
            qp.Object, cmdBus.Object);
        var res = await InvokeAsync(changeHandler, CreateInput(TestUserId), new RequestChangeAuthorizationSettings
        {
            Hash = rm.Hash,
            Confirmed = true,
            EncryptedRequestsDisabled = true,
            CallRequestsDisabled = false
        });
        ((TRpcResult)res).Result.ShouldBeOfType<TBoolTrue>();
        cmdBus.Verify(x => x.PublishAsync(
            It.Is<UpdateAuthorizationSettingsCommand>(c =>
                c.Confirmed == true && c.EncryptedRequestsDisabled == true && c.CallRequestsDisabled == false),
            It.IsAny<CancellationToken>()), Times.Once);

        // 3. DeviceAuthorizationPolicy honors EncryptedRequestsDisabled / CallRequestsDisabled
        qp.Setup(x => x.ProcessAsync(It.IsAny<GetDeviceByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([rm]);
        var policy = new DeviceAuthorizationPolicy(qp.Object);
        (await policy.HasAnyDeviceAcceptingEncryptedRequestsAsync(TestUserId)).ShouldBeFalse();
        (await policy.HasAnyDeviceAcceptingCallsAsync(TestUserId)).ShouldBeFalse();
        (await policy.GetExcludedAuthKeyIdsForEncryptedRequestsAsync(TestUserId)).ShouldContain(5001L);
        (await policy.GetExcludedAuthKeyIdsForCallsAsync(TestUserId)).ShouldContain(5001L);

        // 4. SessionActivityTracker throttles repeated DateActive updates
        var trackBus = new Mock<ICommandBus>();
        var tracker = new SessionActivityTracker(trackBus.Object, NullLogger<SessionActivityTracker>.Instance, throttleSeconds: 300);
        await tracker.RecordActivityAsync(5001L);
        await tracker.RecordActivityAsync(5001L);
        trackBus.Verify(x => x.PublishAsync(It.IsAny<UpdateDeviceDateActiveCommand>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task SessionExpiryBackgroundService_RevokesSessionsOlderThanAuthorizationTtlDays()
    {
        const long uid = 2070002L;
        var now = DateTime.UtcNow.ToTimestamp();
        var devices = fixture.Server!.Database.GetCollection<BsonDocument>("eventflow-devicereadmodel");
        await devices.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("UserId", uid));
        await devices.InsertManyAsync([
            new BsonDocument
            {
                ["_id"] = $"dev-{uid}-expired",
                ["UserId"] = uid,
                ["PermAuthKeyId"] = 81001L,
                ["TempAuthKeyId"] = 91001L,
                ["IsActive"] = true,
                ["DateCreated"] = now - (100 * 86400),
                ["DateActive"] = now - (40 * 86400) // > 30 days TTL -> expired
            },
            new BsonDocument
            {
                ["_id"] = $"dev-{uid}-fresh",
                ["UserId"] = uid,
                ["PermAuthKeyId"] = 81002L,
                ["TempAuthKeyId"] = 91002L,
                ["IsActive"] = true,
                ["DateCreated"] = now - (10 * 86400),
                ["DateActive"] = now - (2 * 86400) // < 30 days TTL -> kept
            }
        ]);

        var ttlStore = new AuthorizationTtlStore(fixture.Server.Database);
        await ttlStore.SetTtlDaysAsync(uid, 30);

        var cmdBus = new Mock<ICommandBus>();
        var eventBus = new Mock<IEventBus>();
        var svc = new SessionExpiryBackgroundService(
            fixture.Server.Database,
            ttlStore,
            cmdBus.Object,
            eventBus.Object,
            NullLogger<SessionExpiryBackgroundService>.Instance);

        var revoked = await svc.SweepExpiredSessionsAsync();
        revoked.ShouldBeGreaterThanOrEqualTo(1);

        cmdBus.Verify(x => x.PublishAsync(
            It.Is<UnRegisterDeviceForAuthKeyCommand>(c => c.PermAuthKeyId == 81001L),
            It.IsAny<CancellationToken>()), Times.Once);
        cmdBus.Verify(x => x.PublishAsync(
            It.Is<UnRegisterDeviceForAuthKeyCommand>(c => c.PermAuthKeyId == 81002L),
            It.IsAny<CancellationToken>()), Times.Never);
        eventBus.Verify(x => x.PublishAsync(
            It.Is<SessionRevokedEvent>(e => e.UserId == uid && e.RevokedPermAuthKeyIdList.Contains(81001L)),
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SetContentSettingsHandler_EnforcesSensitiveCanChange_AndPublishesCommand()
    {
        var userCanChange = new Mock<IUserReadModel>();
        userCanChange.SetupGet(x => x.SensitiveCanChange).Returns(true);
        var userLocked = new Mock<IUserReadModel>();
        userLocked.SetupGet(x => x.SensitiveCanChange).Returns(false);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync((long?)TestUserId)).ReturnsAsync(userCanChange.Object);
        userAppService.Setup(x => x.GetAsync((long?)(TestUserId + 1))).ReturnsAsync(userLocked.Object);

        var cmdBus = new Mock<ICommandBus>();
        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SetContentSettingsHandler",
            userAppService.Object, cmdBus.Object, new Mock<IEventBus>().Object);

        var forbidden = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(TestUserId + 1),
            new RequestSetContentSettings { SensitiveEnabled = true }));
        forbidden.RpcError.ErrorCode.ShouldBe(403);
        forbidden.RpcError.Message.ShouldBe("SENSITIVE_CHANGE_FORBIDDEN");

        var ok = await InvokeAsync(handler, CreateInput(TestUserId),
            new RequestSetContentSettings { SensitiveEnabled = true });
        ((TRpcResult)ok).Result.ShouldBeOfType<TBoolTrue>();
        cmdBus.Verify(x => x.PublishAsync(
            It.Is<UpdateUserSensitiveEnabledCommand>(c => c.SensitiveEnabled == true && c.AggregateId == UserId.Create(TestUserId)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NotifySettings_Unmute_DistinguishesInheritanceFromExplicitZeroAndPartialChanges()
    {
        const long channelId = 800000001L;
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), TestUserId))
            .Returns(new Peer(PeerType.Channel, channelId));
        var bus = new Mock<ICommandBus>();
        UpdatePeerNotifySettingsCommand? published = null;
        bus.Setup(x => x.PublishAsync(It.IsAny<UpdatePeerNotifySettingsCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<PeerNotifySettingsAggregate, PeerNotifySettingsId, IExecutionResult>, CancellationToken>(
                (command, _) => published = (UpdatePeerNotifySettingsCommand)command)
            .ReturnsAsync(ExecutionResult.Success());
        var handler = new Handlers.LatestLayer.Account.UpdateNotifySettingsHandler(
            bus.Object, peerHelper.Object, NullLogger<Handlers.LatestLayer.Account.UpdateNotifySettingsHandler>.Instance);
        var aggregate = new PeerNotifySettingsAggregate(PeerNotifySettingsId.Create(TestUserId, PeerType.Channel, channelId));
        var input = CreateInput(TestUserId) with { DeviceType = DeviceType.Android };

        async Task<TPeerNotifySettings> Update(TInputPeerNotifySettings settings)
        {
            published = null;
            await handler.HandleAsync(input with { ReqMsgId = aggregate.Version + 1 }, new RequestUpdateNotifySettings
            {
                Peer = new TInputNotifyPeer { Peer = new TInputPeerChannel { ChannelId = channelId, AccessHash = 1 } },
                Settings = settings
            });
            await new UpdatePeerNotifySettingsCommandHandler().ExecuteAsync(aggregate, published.ShouldNotBeNull(), default);
            var updated = aggregate.UncommittedEvents.Last().AggregateEvent.ShouldBeOfType<PeerNotifySettingsUpdatedEvent>();
            return new PeerNotifySettingsMapper().Map(updated.PeerNotifySettings);
        }

        await Update(new() { MuteUntil = int.MaxValue, StoriesMuted = true });
        var sound = new TNotificationSoundRingtone { Id = 123 };
        (await Update(new() { Sound = sound })).MuteUntil.ShouldBe(int.MaxValue);

        // Android removes notify2_ when notifications are enabled for the category.
        var inherited = await Update(new() { ShowPreviews = true, Silent = false, Sound = sound });
        inherited.MuteUntil.ShouldBeNull();
        (inherited.CalculateFlags() & 4).ShouldBe(0);
        inherited.StoriesMuted.ShouldBe(true);

        await Update(new() { MuteUntil = int.MaxValue });
        var enabled = await Update(new() { MuteUntil = 0 });
        enabled.MuteUntil.ShouldBe(0);
        (enabled.CalculateFlags() & 4).ShouldBe(4);
        enabled.AndroidSound.ShouldBeOfType<TNotificationSoundRingtone>().Id.ShouldBe(123);

        await Update(new() { MuteUntil = int.MaxValue });
        (await Update(new())).MuteUntil.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task NotifySettings_Topics_Exceptions_Reset_And_StoriesFlags_WorkEndToEnd()
    {
        const long uid = 2070010L;

        // 1. PeerNotifySettingsMapper maps StoriesMuted & StoriesHideSender
        var mapper = new PeerNotifySettingsMapper();
        var mapped = mapper.Map(new PeerNotifySettings(true, false, 1800000000, "default", storiesMuted: true, storiesHideSender: true));
        mapped.StoriesMuted.ShouldBe(true);
        mapped.StoriesHideSender.ShouldBe(true);
        mapped.MuteUntil.ShouldBe(1800000000);

        // 2. Per-topic notify settings persisted in peer_topic_notify_settings via UpdateNotifySettingsHandler & GetNotifySettingsHandler
        var topicStore = new PeerTopicNotifySettingsStore(fixture.Server!.Database);
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns(new Peer(PeerType.Channel, 800000001L));

        var notifyConverter = new Mock<IPeerNotifySettingsConverter>();
        notifyConverter.Setup(x => x.ToPeerNotifySettings(It.IsAny<PeerNotifySettings?>()))
            .Returns((PeerNotifySettings? s) => mapper.Map(s ?? PeerNotifySettings.DefaultSettings));
        notifyConverter.Setup(x => x.ToPeerNotifySettings(It.IsAny<IPeerNotifySettingsReadModel?>()))
            .Returns((IPeerNotifySettingsReadModel? rm) => mapper.Map(rm?.NotifySettings ?? PeerNotifySettings.DefaultSettings));
        var layeredNotify = new Mock<ILayeredService<IPeerNotifySettingsConverter>>();
        layeredNotify.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(notifyConverter.Object);

        var cmdBus = new Mock<ICommandBus>();
        var sender = new Mock<IObjectMessageSender>();
        var updateHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.UpdateNotifySettingsHandler",
            cmdBus.Object, peerHelper.Object, NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.UpdateNotifySettingsHandler>.Instance,
            topicStore, layeredNotify.Object, sender.Object);

        var topicPeer = new TInputNotifyForumTopic
        {
            Peer = new TInputPeerChannel { ChannelId = 800000001L, AccessHash = 1L },
            TopMsgId = 42
        };
        var updRes = await InvokeAsync(updateHandler, CreateInput(uid), new RequestUpdateNotifySettings
        {
            Peer = topicPeer,
            Settings = new TInputPeerNotifySettings
            {
                MuteUntil = 1900000000,
                Silent = true,
                StoriesMuted = true,
                StoriesHideSender = true
            }
        });
        ((TRpcResult)updRes).Result.ShouldBeOfType<TBoolTrue>();

        var getHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetNotifySettingsHandler",
            new Mock<IQueryProcessor>().Object, peerHelper.Object, layeredNotify.Object, topicStore);
        var gotObj = await InvokeAsync(getHandler, CreateInput(uid), new RequestGetNotifySettings { Peer = topicPeer });
        var gotSettings = ((TRpcResult)gotObj).Result.ShouldBeOfType<TPeerNotifySettings>();
        gotSettings.MuteUntil.ShouldBe(1900000000);
        gotSettings.Silent.ShouldBe(true);
        gotSettings.StoriesMuted.ShouldBe(true);
        gotSettings.StoriesHideSender.ShouldBe(true);

        // 3. GetNotifyExceptionsHandler returns topic exception in TUpdates
        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(x => x.GetChannelListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), null))
            .ReturnsAsync(new List<IChat>());
        var exceptionsHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetNotifyExceptionsHandler",
            fixture.Server.Database, peerHelper.Object, topicStore, layeredNotify.Object,
            new Mock<IUserAppService>().Object,
            new Mock<IPhotoAppService>().Object, new Mock<IUserConverterService>().Object,
            chatConverter.Object);
        var excObj = await InvokeAsync(exceptionsHandler, CreateInput(uid), new RequestGetNotifyExceptions());
        var excUpdates = ((TRpcResult)excObj).Result.ShouldBeOfType<TUpdates>();
        excUpdates.Updates.OfType<TUpdateNotifySettings>()
            .Any(u => u.Peer is TNotifyForumTopic { TopMsgId: 42 }).ShouldBeTrue();

        await InvokeAsync(updateHandler, CreateInput(uid) with { DeviceType = DeviceType.Android },
            new RequestUpdateNotifySettings
            {
                Peer = topicPeer,
                Settings = new TInputPeerNotifySettings
                {
                    ShowPreviews = true, Silent = false, Sound = new TNotificationSoundDefault()
                }
            });
        var unmuted = await InvokeAsync(getHandler, CreateInput(uid), new RequestGetNotifySettings { Peer = topicPeer });
        var inherited = ((TRpcResult)unmuted).Result.ShouldBeOfType<TPeerNotifySettings>();
        inherited.MuteUntil.ShouldBeNull();
        inherited.StoriesMuted.ShouldBe(true);

        // 4. ResetNotifySettingsHandler clears topic exceptions and pushes updates
        var resetHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetNotifySettingsHandler",
            fixture.Server.Database, cmdBus.Object, topicStore, layeredNotify.Object, sender.Object);
        var resetRes = await InvokeAsync(resetHandler, CreateInput(uid), new RequestResetNotifySettings());
        ((TRpcResult)resetRes).Result.ShouldBeOfType<TBoolTrue>();
        (await topicStore.GetAsync(uid, PeerType.Channel, 800000001L, 42)).ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task AutoDownloadSettings_And_AutoSaveSettings_PersistPerUser_AndDeleteExceptions()
    {
        const long uid = 2070020L;
        var store = new UserMediaSettingsStore(fixture.Server!.Database);

        // Auto-download save & get
        var saveDl = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SaveAutoDownloadSettingsHandler", store);
        var getDl = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetAutoDownloadSettingsHandler", store);

        await InvokeAsync(saveDl, CreateInput(uid), new RequestSaveAutoDownloadSettings
        {
            High = true,
            Settings = new MyTelegram.Schema.TAutoDownloadSettings
            {
                Disabled = true,
                PhotoSizeMax = 123456,
                VideoSizeMax = 9999999,
                FileSizeMax = 8888888,
                VideoUploadMaxbitrate = 500
            }
        });
        var dlResult = ((TRpcResult)await InvokeAsync(getDl, CreateInput(uid), new RequestGetAutoDownloadSettings()))
            .Result.ShouldBeOfType<MyTelegram.Schema.Account.TAutoDownloadSettings>();
        dlResult.High.Disabled.ShouldBeTrue();
        dlResult.High.PhotoSizeMax.ShouldBe(123456);

        // Auto-save global + peer exception + deleteAutoSaveExceptions
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns(new Peer(PeerType.User, 2070099L));
        var accessHash = new Mock<IAccessHashHelper2>();

        var saveAutoSave = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SaveAutoSaveSettingsHandler",
            store, peerHelper.Object, accessHash.Object, null);
        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(x => x.ToUserListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IReadOnlyCollection<IContactReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .ReturnsAsync(new List<TUser>());
        var getAutoSave = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetAutoSaveSettingsHandler",
            store, new Mock<IUserAppService>().Object,
            new Mock<IPhotoAppService>().Object, userConverter.Object,
            new Mock<IChatConverterService>().Object);
        var delExceptions = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.DeleteAutoSaveExceptionsHandler",
            store, null);

        await InvokeAsync(saveAutoSave, CreateInput(uid), new RequestSaveAutoSaveSettings
        {
            Users = true,
            Settings = new MyTelegram.Schema.TAutoSaveSettings { Photos = true, Videos = false, VideoMaxSize = 10_000_000 }
        });
        await InvokeAsync(saveAutoSave, CreateInput(uid), new RequestSaveAutoSaveSettings
        {
            Peer = new TInputPeerUser { UserId = 2070099L, AccessHash = 1L },
            Settings = new MyTelegram.Schema.TAutoSaveSettings { Photos = false, Videos = true, VideoMaxSize = 5_000_000 }
        });

        var autoSave = ((TRpcResult)await InvokeAsync(getAutoSave, CreateInput(uid), new RequestGetAutoSaveSettings()))
            .Result.ShouldBeOfType<MyTelegram.Schema.Account.TAutoSaveSettings>();
        autoSave.UsersSettings.Photos.ShouldBeTrue();
        autoSave.Exceptions.Count.ShouldBe(1);
        autoSave.Exceptions[0].Settings.Videos.ShouldBeTrue();

        await InvokeAsync(delExceptions, CreateInput(uid), new RequestDeleteAutoSaveExceptions());
        var afterDel = ((TRpcResult)await InvokeAsync(getAutoSave, CreateInput(uid), new RequestGetAutoSaveSettings()))
            .Result.ShouldBeOfType<MyTelegram.Schema.Account.TAutoSaveSettings>();
        afterDel.Exceptions.Count.ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task InvalidateSignInCodes_And_ReportProfilePhoto_WorkCorrectly()
    {
        const long uid = 2070030L;
        var now = DateTime.UtcNow.ToTimestamp();

        // Seed an active AppCodeReadModel doc for caller's phone
        var appCodes = fixture.Server!.Database.GetCollection<BsonDocument>("eventflow-appcodereadmodel");
        await appCodes.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("PhoneNumber", "12025550777"));
        await appCodes.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "appcode-12025550777-h1",
            ["PhoneNumber"] = "12025550777",
            ["PhoneCodeHash"] = "h1",
            ["Code"] = "98765",
            ["Expire"] = now + 300,
            ["Canceled"] = false
        });

        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(x => x.PhoneNumber).Returns("12025550777");
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync((long?)uid)).ReturnsAsync(userRm.Object);
        var cmdBus = new Mock<ICommandBus>();

        var invalidateHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.InvalidateSignInCodesHandler",
            userApp.Object, fixture.Server.Database, cmdBus.Object);
        var invRes = await InvokeAsync(invalidateHandler, CreateInput(uid), new RequestInvalidateSignInCodes
        {
            Codes = ["98765", "00000"]
        });
        ((TRpcResult)invRes).Result.ShouldBeOfType<TBoolTrue>();
        cmdBus.Verify(x => x.PublishAsync(
            It.Is<CancelCodeCommand>(c => c.PhoneNumber == "12025550777" && c.PhoneCodeHash == "h1"),
            It.IsAny<CancellationToken>()), Times.Once);

        // ReportProfilePhoto persists to profile_photo_reports
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns(new Peer(PeerType.User, 2070031L));
        var reportHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ReportProfilePhotoHandler",
            fixture.Server.Database, peerHelper.Object, new Mock<IAccessHashHelper2>().Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.ReportProfilePhotoHandler>.Instance);

        var emptyPhotoEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(reportHandler, CreateInput(uid),
            new RequestReportProfilePhoto
            {
                Peer = new TInputPeerUser { UserId = 2070031L, AccessHash = 1L },
                PhotoId = new TInputPhotoEmpty(),
                Reason = new TInputReportReasonSpam(),
                Message = "spam"
            }));
        emptyPhotoEx.RpcError.Message.ShouldBe("PHOTO_ID_INVALID");

        var repRes = await InvokeAsync(reportHandler, CreateInput(uid), new RequestReportProfilePhoto
        {
            Peer = new TInputPeerUser { UserId = 2070031L, AccessHash = 1L },
            PhotoId = new TInputPhoto { Id = 445566L, AccessHash = 12L, FileReference = new byte[4] },
            Reason = new TInputReportReasonSpam(),
            Message = "spam avatar"
        });
        ((TRpcResult)repRes).Result.ShouldBeOfType<TBoolTrue>();

        var reportDoc = await fixture.Server.Database.GetCollection<BsonDocument>("profile_photo_reports")
            .Find(Builders<BsonDocument>.Filter.Eq("PhotoId", 445566L))
            .FirstOrDefaultAsync();
        reportDoc.ShouldNotBeNull();
        reportDoc["ReporterUserId"].AsInt64.ShouldBe(uid);
    }

    [RequiresMongoDbFact]
    public async Task WebAuthorizations_AreBackedByDedicatedCollection_DecoupledFromDeviceReadModel()
    {
        const long uid = 2070040L;
        var store = new WebAuthorizationStore(fixture.Server!.Database);
        await store.DeleteAllByUserIdAsync(uid);

        var rec1 = await store.RecordAsync(uid, botId: 9001L, domain: "shop.example.com", browser: "Chrome", platform: "Linux", ip: "10.0.0.1", region: "US");
        var rec2 = await store.RecordAsync(uid, botId: 9002L, domain: "blog.example.com", browser: "Safari", platform: "iOS", ip: "10.0.0.2", region: "UK");

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(x => x.ToUserListAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IReadOnlyCollection<IContactReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .ReturnsAsync(new List<TUser>());
        var getHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetWebAuthorizationsHandler",
            store, new Mock<IUserAppService>().Object, new Mock<IPhotoAppService>().Object, userConverter.Object);
        var list = ((TRpcResult)await InvokeAsync(getHandler, CreateInput(uid), new RequestGetWebAuthorizations()))
            .Result.ShouldBeOfType<TWebAuthorizations>();
        list.Authorizations.Count.ShouldBe(2);
        list.Authorizations.Select(a => a.Domain).ShouldContain("shop.example.com");
        list.Authorizations.Select(a => a.Domain).ShouldContain("blog.example.com");

        // Reset one by hash
        var resetOne = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetWebAuthorizationHandler",
            store, NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetWebAuthorizationHandler>.Instance);
        await InvokeAsync(resetOne, CreateInput(uid), new RequestResetWebAuthorization { Hash = rec1.Hash });
        (await store.GetByUserIdAsync(uid)).Count.ShouldBe(1);

        // Unknown hash -> HASH_INVALID
        var hashEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(resetOne, CreateInput(uid),
            new RequestResetWebAuthorization { Hash = 999999999L }));
        hashEx.RpcError.Message.ShouldBe("HASH_INVALID");

        // Reset all
        var resetAll = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ResetWebAuthorizationsHandler", store);
        await InvokeAsync(resetAll, CreateInput(uid), new RequestResetWebAuthorizations());
        (await store.GetByUserIdAsync(uid)).ShouldBeEmpty();
    }

    [RequiresMongoDbFact]
    public async Task SendVerifyPhoneCode_And_VerifyPhone_ScopeByUser_AndDistinguishInvalidVsExpired()
    {
        const long uid = 2070050L;
        string? sentCode = null;
        var botCodeQueue = new Mock<IBotCodeQueue>();
        botCodeQueue.SetupGet(x => x.Enabled).Returns(true);
        botCodeQueue.Setup(x => x.PublishAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>()))
            .Callback<string, string, long?>((_, code, _) => sentCode = code)
            .Returns(Task.CompletedTask);

        var sendHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SendVerifyPhoneCodeHandler",
            fixture.Server!.Database, botCodeQueue.Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.SendVerifyPhoneCodeHandler>.Instance);

        var sentObj = await InvokeAsync(sendHandler, CreateInput(uid), new RequestSendVerifyPhoneCode
        {
            PhoneNumber = "+12025550555",
            Settings = new TCodeSettings()
        });
        var sent = ((TRpcResult)sentObj).Result.ShouldBeOfType<MyTelegram.Schema.Auth.TSentCode>();
        sentCode.ShouldNotBeNull();
        sentCode!.Length.ShouldBe(5);

        var passportVerif = new Mock<IPassportVerificationStore>();
        var verifyHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.VerifyPhoneHandler",
            fixture.Server.Database, passportVerif.Object);

        // Wrong code -> PHONE_CODE_INVALID
        var wrongEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(verifyHandler, CreateInput(uid),
            new RequestVerifyPhone { PhoneNumber = "+12025550555", PhoneCodeHash = sent.PhoneCodeHash, PhoneCode = "000000" }));
        wrongEx.RpcError.Message.ShouldBe("PHONE_CODE_INVALID");

        // Different user trying to verify someone else's code -> PHONE_CODE_EXPIRED (scoped by UserId!)
        var otherUserEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(verifyHandler, CreateInput(uid + 1),
            new RequestVerifyPhone { PhoneNumber = "+12025550555", PhoneCodeHash = sent.PhoneCodeHash, PhoneCode = sentCode }));
        otherUserEx.RpcError.Message.ShouldBe("PHONE_CODE_EXPIRED");

        // Correct user + code -> succeeds
        var ok = await InvokeAsync(verifyHandler, CreateInput(uid), new RequestVerifyPhone
        {
            PhoneNumber = "+12025550555",
            PhoneCodeHash = sent.PhoneCodeHash,
            PhoneCode = sentCode
        });
        ((TRpcResult)ok).Result.ShouldBeOfType<TBoolTrue>();
        passportVerif.Verify(x => x.SetPhoneVerifiedAsync(uid, "+12025550555"), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task AuthKeyBindingGuard_DoesNotLogOutDuringSignInProjectionLag()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long key = -9007199254740997L, user = 2070001L;
        var guard = new AuthKeyBindingGuard(mongo.Database);
        var keys = mongo.Database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
        var id = new BsonDocument("_id", "authkey-a");
        await keys.InsertOneAsync(new BsonDocument
            { ["_id"] = "authkey-a", ["AuthKeyId"] = key, ["UserId"] = 0L, ["IsActive"] = true });

        async Task<RpcError> Rejected(long caller) =>
            (await Should.ThrowAsync<RpcException>(() => guard.EnsureActiveAsync(key, caller))).RpcError;

        (await Rejected(user)).Message.ShouldBe("AUTH_KEY_UNREGISTERED");
        await guard.BeginPasswordLoginAsync(key, user);
        (await Rejected(user)).Message.ShouldBe("SESSION_PASSWORD_NEEDED");
        (await Rejected(user + 1)).Message.ShouldBe("AUTH_KEY_UNREGISTERED");
        await guard.ConsumePasswordLoginAsync(key, user);
        await guard.ClaimVerifiedOwnershipAsync(key, user);
        (await Rejected(user)).ErrorCode.ShouldBe(500);
        (await Rejected(user + 1)).Message.ShouldBe("AUTH_KEY_UNREGISTERED");

        var owners = mongo.Database.GetCollection<BsonDocument>("authkey-owner-registry");
        var ownerKey = new BsonDocument("PermAuthKeyId", key);
        await owners.UpdateOneAsync(ownerKey, Builders<BsonDocument>.Update.Set("State", "Quarantined"));
        (await Rejected(user)).Message.ShouldBe("AUTH_KEY_UNREGISTERED");
        await owners.UpdateOneAsync(ownerKey, Builders<BsonDocument>.Update.Set("State", "Active"));
        await keys.UpdateOneAsync(id, Builders<BsonDocument>.Update.Set("UserId", user));
        await guard.EnsureActiveAsync(key, user);
        (await guard.CanPersonalizeConfigAsync(key, user)).ShouldBeTrue();
        (await guard.CanPersonalizeConfigAsync(key, user + 1)).ShouldBeFalse();
        await keys.UpdateOneAsync(id, Builders<BsonDocument>.Update.Set("IsActive", false));
        (await guard.CanPersonalizeConfigAsync(key, user)).ShouldBeFalse();
        (await Rejected(user)).Message.ShouldBe("AUTH_KEY_UNREGISTERED");
    }

    [RequiresMongoDbFact]
    public async Task AuthKeyBindingGuard_MatchesAnonymousCreationAndDuplicateOwnerAcrossBothAggregates()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long key = -9007199254740997L, user = 2070001L;
        var guard = new AuthKeyBindingGuard(mongo.Database);
        var keys = mongo.Database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
        await keys.InsertOneAsync(new BsonDocument
            { ["_id"] = "authkey-a", ["AuthKeyId"] = key, ["UserId"] = user, ["IsActive"] = true });
        var events = mongo.Database.GetCollection<BsonDocument>("eventflow.events");
        await events.InsertManyAsync([
            new BsonDocument
            {
                ["AggregateId"] = DeviceId.Create(key).Value,
                ["Metadata"] = "{\"event_name\":\"DeviceCreatedEvent\"}",
                ["Data"] = System.Text.Json.JsonSerializer.Serialize(new { PermAuthKeyId = key })
            },
            new BsonDocument
            {
                ["AggregateId"] = "authkey-a",
                ["Metadata"] = "{\"event_name\":\"BindUserIdToAuthKeyEvent\"}",
                ["Data"] = new BsonDocument { ["PermAuthKeyId"] = key, ["UserId"] = user }
            }
        ]);
        await guard.ClaimVerifiedOwnershipAsync(key, user);
        await guard.EnsureActiveAsync(key, user);
        await guard.EnsurePasswordContextAsync(key, user, false);
        await Should.ThrowAsync<RpcException>(() => guard.EnsurePasswordContextAsync(key, user, true));
        await Should.ThrowAsync<RpcException>(() => guard.EnsureActiveAsync(key, user + 1));
        await keys.UpdateOneAsync(new BsonDocument("_id", "authkey-a"), Builders<BsonDocument>.Update.Set("IsActive", false));
        await Should.ThrowAsync<RpcException>(() => guard.EnsureActiveAsync(key, user));
        await Should.ThrowAsync<RpcException>(() => guard.EnsureAlternativeLoginAsync(key, user));
        await Should.ThrowAsync<RpcException>(() => guard.EnsurePasswordContextAsync(key, user, false));
        await guard.EnsureCanBindAsync(key, user);
        await Should.ThrowAsync<RpcException>(() => guard.ConsumePasswordLoginAsync(key, user));
        await guard.BeginPasswordLoginAsync(key, user);
        await guard.EnsurePasswordContextAsync(key, user, true);
        await guard.EnsurePasswordContextAsync(key, user, false);
        await Should.ThrowAsync<RpcException>(() => guard.EnsurePasswordContextAsync(key, user + 1, false));
        await Should.ThrowAsync<RpcException>(() => guard.ConsumePasswordLoginAsync(key, user + 1));
        await guard.ConsumePasswordLoginAsync(key, user);
        await Should.ThrowAsync<RpcException>(() => guard.EnsurePasswordContextAsync(key, user, false));
        await Should.ThrowAsync<RpcException>(() => guard.ConsumePasswordLoginAsync(key, user));
        await guard.BeginPasswordLoginAsync(key, user);
        await events.InsertOneAsync(new BsonDocument
        {
            ["AggregateId"] = "authkey-a", ["AggregateSequenceNumber"] = 4,
            ["Metadata"] = "{\"event_name\":\"AuthKeyUnRegisteredEvent\"}"
        });
        await Should.ThrowAsync<RpcException>(() => guard.ConsumePasswordLoginAsync(key, user));
    }

    [RequiresMongoDbFact]
    public async Task AuthKeyBindingGuard_RevokedKeyCanReturnOnlyToOriginalOwner()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long permAuthKeyId = 987654321L;
        const long currentUserId = 2070001L;
        const long previousUserId = 2070002L;
        var aggregateId = DeviceId.Create(permAuthKeyId).Value;
        await mongo.Database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = aggregateId,
            ["AuthKeyId"] = permAuthKeyId,
            ["UserId"] = currentUserId,
            ["IsActive"] = false
        });

        // A revoked key remains pinned to its original owner.
        await mongo.Database.GetCollection<BsonDocument>("eventflow.events").InsertOneAsync(new BsonDocument
        {
            ["AggregateId"] = aggregateId,
            ["Metadata"] = "{\"event_name\":\"BindUserIdToAuthKeyEvent\"}",
            ["Data"] = System.Text.Json.JsonSerializer.Serialize(new { PermAuthKeyId = permAuthKeyId, UserId = previousUserId })
        });

        var guard = new AuthKeyBindingGuard(mongo.Database);
        await Should.ThrowAsync<RpcException>(() => guard.EnsureCanBindAsync(permAuthKeyId, previousUserId));

        await mongo.Database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel").UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("AuthKeyId", permAuthKeyId),
            Builders<BsonDocument>.Update.Set("IsActive", true));
        await Should.ThrowAsync<RpcException>(() => guard.EnsureCanBindAsync(permAuthKeyId, previousUserId));
        await Should.ThrowAsync<RpcException>(() => guard.EnsureCanBindAsync(permAuthKeyId, currentUserId));
        var quarantined = await mongo.Database.GetCollection<BsonDocument>("authkey-owner-registry")
            .Find(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId)).SingleAsync();
        quarantined["State"].AsString.ShouldBe("Quarantined");
        quarantined["HistoricalOwners"].AsBsonArray.Count.ShouldBe(2);
        await guard.EnsureCanBindAsync(123L, 2070002L);
    }

    [RequiresMongoDbFact]
    public async Task AuthKeyBindingGuard_ClaimsUnboundKeyAtomicallyAndAllowsOnlySameOwner()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long permAuthKeyId = 987654323L;
        const long ownerUserId = 2070001L;
        const long otherUserId = 2070002L;
        var guard = new AuthKeyBindingGuard(mongo.Database);

        await guard.ClaimVerifiedOwnershipAsync(permAuthKeyId, ownerUserId);
        await guard.EnsureCanBindAsync(permAuthKeyId, ownerUserId);
        await Should.ThrowAsync<RpcException>(() => guard.ClaimVerifiedOwnershipAsync(permAuthKeyId, otherUserId));

        var registry = await mongo.Database.GetCollection<BsonDocument>("authkey-owner-registry")
            .Find(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId)).SingleAsync();
        registry["OwnerUserId"].ToInt64().ShouldBe(ownerUserId);
        registry["State"].AsString.ShouldBe("Active");
        (await mongo.Database.GetCollection<BsonDocument>("authkey-owner-registry").CountDocumentsAsync(
            Builders<BsonDocument>.Filter.Empty)).ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task AuthKeyBindingGuard_UsesOriginalDeviceCreatedOwnerWhenNoBindEventExists()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long permAuthKeyId = 987654325L;
        const long originalOwner = 2070001L;
        var aggregateId = DeviceId.Create(permAuthKeyId).Value;
        await mongo.Database.GetCollection<BsonDocument>("eventflow.events").InsertOneAsync(new BsonDocument
        {
            ["AggregateId"] = aggregateId,
            ["Metadata"] = "{\"event_name\":\"DeviceCreatedEvent\"}",
            ["Data"] = System.Text.Json.JsonSerializer.Serialize(new
            {
                PermAuthKeyId = permAuthKeyId,
                UserId = originalOwner
            })
        });

        var guard = new AuthKeyBindingGuard(mongo.Database);
        await guard.EnsureCanBindAsync(permAuthKeyId, originalOwner);
        await Should.ThrowAsync<RpcException>(() => guard.ClaimVerifiedOwnershipAsync(permAuthKeyId, 2070002L));
        (await mongo.Database.GetCollection<BsonDocument>("authkey-owner-registry")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty)).ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task AuthKeyBindingGuard_ConcurrentFirstClaimsCannotAssignTwoOwners()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long permAuthKeyId = 987654324L;
        var firstGuard = new AuthKeyBindingGuard(mongo.Database);
        var secondGuard = new AuthKeyBindingGuard(mongo.Database);

        var first = CaptureAsync(() => firstGuard.ClaimVerifiedOwnershipAsync(permAuthKeyId, 2070001L));
        var second = CaptureAsync(() => secondGuard.ClaimVerifiedOwnershipAsync(permAuthKeyId, 2070002L));
        var outcomes = await Task.WhenAll(first, second);

        outcomes.Count(result => result == null).ShouldBe(1);
        outcomes.Count(result => result is RpcException).ShouldBe(1);
        var registry = await mongo.Database.GetCollection<BsonDocument>("authkey-owner-registry")
            .Find(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId)).SingleAsync();
        registry["OwnerUserId"].ToInt64().ShouldBeOneOf(2070001L, 2070002L);

        static async Task<Exception?> CaptureAsync(Func<Task> action)
        {
            try
            {
                await action();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }

    [RequiresMongoDbFact]
    public async Task AuthKeyBindingGuard_RejectsMalformedOwnerWithoutChangingBinding()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const long permAuthKeyId = 987654322L;
        var aggregateId = DeviceId.Create(permAuthKeyId).Value;
        var authKeys = mongo.Database.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
        await authKeys.InsertOneAsync(new BsonDocument
        {
            ["_id"] = aggregateId,
            ["AuthKeyId"] = permAuthKeyId,
            ["UserId"] = "unknown",
            ["IsActive"] = false
        });

        var guard = new AuthKeyBindingGuard(mongo.Database);
        await Should.ThrowAsync<RpcException>(() => guard.EnsureCanBindAsync(permAuthKeyId, 2070002L));

        var binding = await authKeys.Find(Builders<BsonDocument>.Filter.Eq("AuthKeyId", permAuthKeyId)).SingleAsync();
        binding["UserId"].AsString.ShouldBe("unknown");
        binding["IsActive"].AsBoolean.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task SessionFreshnessChecker_Enforces24HourRule_WhenEnabled_AndRespectsConfigDisable()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var events = mongo.Database.GetCollection<BsonDocument>("eventflow.events");
        var now = DateTime.UtcNow.ToTimestamp();
        BsonDocument Binding(long key, int sequence, long date) => new()
        {
            ["AggregateId"] = DeviceId.Create(key).Value,
            ["AggregateSequenceNumber"] = sequence,
            ["Metadata"] = """{"event_name":"BindUidToDeviceEvent"}""",
            ["Data"] = System.Text.Json.JsonSerializer.Serialize(new { UserId = TestUserId, Date = date })
        };
        await events.InsertManyAsync([Binding(1001, 1, now - 100000), Binding(1001, 2, now - 3600),
            Binding(1002, 1, now - 100000)]);

        var enforced = new SessionFreshnessChecker(mongo.Database,
            new StaticOptionsMonitor<SessionFreshnessOptions>(new SessionFreshnessOptions
            {
                EnforceFreshness = true,
                MinSessionAgeSeconds = 86400
            }));

        var phoneEx = await Should.ThrowAsync<RpcException>(() =>
            enforced.EnsureFreshForChangePhoneAsync(CreateInput(TestUserId, permAuthKeyId: 1001L)));
        phoneEx.RpcError.ErrorCode.ShouldBe(406);
        phoneEx.RpcError.Message.ShouldBe("FRESH_CHANGE_PHONE_FORBIDDEN");

        var resetEx = await Should.ThrowAsync<RpcException>(() =>
            enforced.EnsureFreshForResetAuthorizationAsync(CreateInput(TestUserId, permAuthKeyId: 1001L)));
        resetEx.RpcError.ErrorCode.ShouldBe(406);
        resetEx.RpcError.Message.ShouldBe("FRESH_RESET_AUTHORISATION_FORBIDDEN");

        var fresh = await Should.ThrowAsync<RpcException>(() =>
            enforced.EnsureMatureAsync(CreateInput(TestUserId, permAuthKeyId: 1001L)));
        fresh.RpcError.Message.ShouldStartWith("SESSION_TOO_FRESH_");
        await Should.ThrowAsync<RpcException>(() =>
            enforced.EnsureMatureAsync(CreateInput(TestUserId + 1, permAuthKeyId: 1002L)));
        await Should.ThrowAsync<RpcException>(() =>
            enforced.EnsureMatureAsync(CreateInput(TestUserId, permAuthKeyId: 1003L)));
        await enforced.EnsureMatureAsync(CreateInput(TestUserId, permAuthKeyId: 1002L));
        var revoked = Binding(1002, 2, now);
        revoked["Metadata"] = """{"event_name":"DeviceAuthKeyUnRegisteredEvent"}""";
        // Old session (>24h) passes
        await enforced.EnsureFreshForChangePhoneAsync(CreateInput(TestUserId, permAuthKeyId: 1002L));
        await enforced.EnsureFreshForResetAuthorizationAsync(CreateInput(TestUserId, permAuthKeyId: 1002L));

        await events.InsertOneAsync(revoked);
        await Should.ThrowAsync<RpcException>(() =>
            enforced.EnsureMatureAsync(CreateInput(TestUserId, permAuthKeyId: 1002L)));

        // Disabled via config -> fresh session passes
        var disabled = new SessionFreshnessChecker(mongo.Database,
            new StaticOptionsMonitor<SessionFreshnessOptions>(new SessionFreshnessOptions { EnforceFreshness = false }));
        await disabled.EnsureFreshForChangePhoneAsync(CreateInput(TestUserId, permAuthKeyId: 1001L));
    }

    [RequiresMongoDbFact]
    public async Task ReactionsNotifySettings_UsesDedicatedCollection_AndPushesUpdate()
    {
        const long uid = 2070060L;
        var store = new ReactionsNotifySettingsStore(fixture.Server!.Database);
        var sender = new Mock<IObjectMessageSender>();

        var setHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SetReactionsNotifySettingsHandler",
            store, sender.Object, NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.SetReactionsNotifySettingsHandler>.Instance);
        var getHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetReactionsNotifySettingsHandler",
            store);

        var newSettings = new TReactionsNotifySettings
        {
            ShowPreviews = false,
            MessagesNotifyFrom = new TReactionNotificationsFromContacts(),
            StoriesNotifyFrom = new TReactionNotificationsFromAll(),
            Sound = new TNotificationSoundNone()
        };

        var saved = ((TRpcResult)await InvokeAsync(setHandler, CreateInput(uid, permAuthKeyId: 333L),
            new RequestSetReactionsNotifySettings { Settings = newSettings }))
            .Result.ShouldBeOfType<TReactionsNotifySettings>();
        saved.ShowPreviews.ShouldBeFalse();
        saved.MessagesNotifyFrom.ShouldBeOfType<TReactionNotificationsFromContacts>();
        saved.Sound.ShouldBeOfType<TNotificationSoundNone>();

        var fetched = ((TRpcResult)await InvokeAsync(getHandler, CreateInput(uid), new RequestGetReactionsNotifySettings()))
            .Result.ShouldBeOfType<TReactionsNotifySettings>();
        fetched.ShowPreviews.ShouldBeFalse();
        fetched.MessagesNotifyFrom.ShouldBeOfType<TReactionNotificationsFromContacts>();

        // Verify update was pushed to other sessions (excluding permAuthKeyId 333)
        sender.Verify(x => x.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == uid),
            It.IsAny<TUpdates>(),
            333L,
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<int>(),
            It.IsAny<int?>(),
            It.IsAny<long>(),
            It.IsAny<PushData?>(),
            It.IsAny<List<long>?>()), Times.Once);
    }

    [Fact]
    public async Task PrivacyHandlers_PopulateUsersChats_ValidateAccessHash_AndUsePermAuthKeyId()
    {
        var privacyService = new Mock<IPrivacyService>();
        var rule = new TPrivacyValueAllowUsers { Users = [2070071L] };
        privacyService.Setup(x => x.GetPrivacyRulesAsync(TestUserId, It.IsAny<PrivacyType>()))
            .ReturnsAsync([rule]);
        privacyService.Setup(x => x.SetPrivacyRulesAsync(TestUserId, It.IsAny<PrivacyType>(), It.IsAny<List<PrivacyRuleEntry>>()))
            .Returns(Task.CompletedTask);

        var resolvedUser = new TUser { Id = 2070071L, FirstName = "Friend" };
        var entitiesHelper = new Mock<IPrivacyEntitiesHelper>();
        entitiesHelper.Setup(x => x.LoadEntitiesAsync(It.IsAny<IRequestInput>(), It.IsAny<IEnumerable<IPrivacyRule>>()))
            .ReturnsAsync((new TVector<IUser> { resolvedUser }, new TVector<IChat>()));

        var getHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetPrivacyHandler",
            privacyService.Object, entitiesHelper.Object);
        var got = ((TRpcResult)await InvokeAsync(getHandler, CreateInput(TestUserId),
            new RequestGetPrivacy { Key = new TInputPrivacyKeyStatusTimestamp() }))
            .Result.ShouldBeOfType<TPrivacyRules>();
        got.Users.Count.ShouldBe(1);
        got.Users[0].Id.ShouldBe(2070071L);

        var sender = new Mock<IObjectMessageSender>();
        var accessHash = new Mock<IAccessHashHelper2>();
        var setHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.SetPrivacyHandler",
            privacyService.Object, sender.Object, accessHash.Object, entitiesHelper.Object);

        await InvokeAsync(setHandler, CreateInput(TestUserId, permAuthKeyId: 888L), new RequestSetPrivacy
        {
            Key = new TInputPrivacyKeyStatusTimestamp(),
            Rules = [new TInputPrivacyValueAllowUsers { Users = [new TInputUser { UserId = 2070071L, AccessHash = 123L }] }]
        });

        accessHash.Verify(x => x.CheckAccessHashAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputUser>()), Times.Once);
        sender.Verify(x => x.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == TestUserId),
            It.IsAny<TUpdates>(),
            888L, // uses PermAuthKeyId, NOT AuthKeyId!
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<int>(),
            It.IsAny<int?>(),
            It.IsAny<long>(),
            It.IsAny<PushData?>(),
            It.IsAny<List<long>?>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task ToggleNoPaidMessagesException_ValidatesMonoforumAdmin_RefundsStars_AndEmitsUpdate()
    {
        const long adminId = 2070080L;
        const long senderUserId = 2070081L;
        const long monoForumId = 900000100L;
        const long broadcastChannelId = 900000101L;

        // Seed a paid_messages_revenue record + linked broadcast channel Stars balance in MongoDB
        var revenueCol = fixture.Server!.Database.GetCollection<BsonDocument>("paid_messages_revenue");
        await revenueCol.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("ParentPeerId", monoForumId));
        await revenueCol.InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"rev-mono-{Guid.NewGuid():N}",
            ["ParentPeerId"] = monoForumId,
            ["SenderUserId"] = senderUserId,
            ["ReceiverUserId"] = adminId,
            ["StarsAmount"] = 50L,
            ["Refunded"] = false,
            ["Date"] = DateTime.UtcNow.ToTimestamp()
        });
        await ChannelRevenueHelper.CreditAsync(
            fixture.Server.Database,
            broadcastChannelId,
            ChannelRevenueHelper.StarsCurrency,
            100L);

        var monoChannel = new Mock<IChannelReadModel>();
        monoChannel.SetupGet(x => x.ChannelId).Returns(monoForumId);
        monoChannel.SetupGet(x => x.IsMonoforum).Returns(true);
        monoChannel.SetupGet(x => x.CreatorId).Returns(adminId);
        monoChannel.SetupGet(x => x.LinkedMonoforumId).Returns(broadcastChannelId);
        monoChannel.SetupGet(x => x.AdminList).Returns(new List<ChatAdmin>());

        var broadcastChannel = new Mock<IChannelReadModel>();
        broadcastChannel.SetupGet(x => x.ChannelId).Returns(broadcastChannelId);
        broadcastChannel.SetupGet(x => x.CreatorId).Returns(adminId);
        broadcastChannel.SetupGet(x => x.AdminList).Returns(new List<ChatAdmin>());

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetAsync((long?)monoForumId)).ReturnsAsync(monoChannel.Object);
        channelApp.Setup(x => x.GetAsync((long?)broadcastChannelId)).ReturnsAsync(broadcastChannel.Object);

        var userApp = new Mock<IUserAppService>();
        var senderUser = new Mock<IUserReadModel>();
        senderUser.SetupGet(x => x.UserId).Returns(senderUserId);
        userApp.Setup(x => x.GetAsync((long?)senderUserId)).ReturnsAsync(senderUser.Object);

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns(new Peer(PeerType.Channel, monoForumId));
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputUser>(), It.IsAny<long>()))
            .Returns(new Peer(PeerType.User, senderUserId));

        var peerSettings = new Mock<IPeerSettingsService>();
        var objSender = new Mock<IObjectMessageSender>();
        var handler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.ToggleNoPaidMessagesExceptionHandler",
            fixture.Server.Database,
            new Mock<IMessageAppService>().Object,
            new Mock<IAccessHashHelper2>().Object,
            peerHelper.Object,
            peerSettings.Object,
            userApp.Object,
            channelApp.Object,
            objSender.Object,
            NullLogger<MyTelegram.Messenger.Handlers.LatestLayer.Account.ToggleNoPaidMessagesExceptionHandler>.Instance);

        // Non-admin rejected with CHAT_ADMIN_REQUIRED
        var nonAdminEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, CreateInput(adminId + 99),
            new RequestToggleNoPaidMessagesException
            {
                ParentPeer = new TInputPeerChannel { ChannelId = monoForumId, AccessHash = 1L },
                UserId = new TInputUser { UserId = senderUserId, AccessHash = 1L },
                RequirePayment = false
            }));
        nonAdminEx.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");

        // Admin toggles exception with RefundCharged = true -> refunds 50 Stars and emits TUpdateMonoForumNoPaidException
        var balanceBefore = await StarsBalanceHelper.GetBalanceAsync(fixture.Server.Database, senderUserId);
        var ok = await InvokeAsync(handler, CreateInput(adminId), new RequestToggleNoPaidMessagesException
        {
            ParentPeer = new TInputPeerChannel { ChannelId = monoForumId, AccessHash = 1L },
            UserId = new TInputUser { UserId = senderUserId, AccessHash = 1L },
            RequirePayment = false,
            RefundCharged = true
        });
        ((TRpcResult)ok).Result.ShouldBeOfType<TBoolTrue>();

        var balanceAfter = await StarsBalanceHelper.GetBalanceAsync(fixture.Server.Database, senderUserId);
        (balanceAfter - balanceBefore).ShouldBe(50L);

        objSender.Verify(x => x.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == adminId),
            It.Is<TUpdates>(u => u.Updates.OfType<TUpdateMonoForumNoPaidException>().Any(e => e.ChannelId == monoForumId && e.Exception)),
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<long?>(),
            It.IsAny<int>(),
            It.IsAny<int?>(),
            It.IsAny<long>(),
            It.IsAny<PushData?>(),
            It.IsAny<List<long>?>()), Times.Once);
    }

    [Fact]
    public async Task RestrictedStatusEmojis_GlobalPrivacyPolicy_And_SessionLocationResolverLifetime()
    {
        // 1. EmojiStatusesHelper uses unsigned VectorHashHelper & GetChannelRestrictedStatusEmojisHandler sets Hash
        var ids = new List<long> { 5300001L, 5300002L, -100L };
        var expectedHash = VectorHashHelper.ComputeHash(ids);
        MyTelegram.Messenger.Handlers.LatestLayer.Account.EmojiStatusesHelper.CalculateHash(ids).ShouldBe(expectedHash);

        var validator = new Mock<IChannelEmojiStatusValidator>();
        validator.Setup(x => x.GetRestrictedDocumentIdsAsync()).ReturnsAsync(ids);
        var emojiHandler = CreateMessengerHandler("MyTelegram.Messenger.Handlers.LatestLayer.Account.GetChannelRestrictedStatusEmojisHandler",
            validator.Object);

        var modified = ((TRpcResult)await InvokeAsync(emojiHandler, CreateInput(TestUserId),
            new RequestGetChannelRestrictedStatusEmojis { Hash = 0 }))
            .Result.ShouldBeOfType<TEmojiList>();
        modified.Hash.ShouldBe(expectedHash);

        var notModified = ((TRpcResult)await InvokeAsync(emojiHandler, CreateInput(TestUserId),
            new RequestGetChannelRestrictedStatusEmojis { Hash = expectedHash }))
            .Result.ShouldBeOfType<TEmojiListNotModified>();
        notModified.ShouldNotBeNull();

        // 2. GlobalPrivacyPolicy enforces KeepArchivedUnmuted & KeepArchivedFolders
        var privacyApp = new Mock<IPrivacyAppService>();
        privacyApp.Setup(x => x.GetGlobalPrivacySettingsAsync(TestUserId))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(false, KeepArchivedUnmuted: true, KeepArchivedFolders: false, false, false, null));
        var globalPolicy = new GlobalPrivacyPolicy(privacyApp.Object);
        (await globalPolicy.ShouldUnarchiveOnIncomingMessageAsync(TestUserId, isPeerMuted: false, isPeerInCustomFolder: false)).ShouldBeFalse();

        privacyApp.Setup(x => x.GetGlobalPrivacySettingsAsync(TestUserId))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(false, KeepArchivedUnmuted: false, KeepArchivedFolders: true, false, false, null));
        (await globalPolicy.ShouldUnarchiveOnIncomingMessageAsync(TestUserId, isPeerMuted: false, isPeerInCustomFolder: true)).ShouldBeFalse();
        (await globalPolicy.ShouldUnarchiveOnIncomingMessageAsync(TestUserId, isPeerMuted: false, isPeerInCustomFolder: false)).ShouldBeTrue();

        // 3. SessionLocationResolver is ISingletonDependency (NOT ITransientDependency)
        typeof(ISingletonDependency).IsAssignableFrom(typeof(SessionLocationResolver)).ShouldBeTrue();
        typeof(ITransientDependency).IsAssignableFrom(typeof(SessionLocationResolver)).ShouldBeFalse();
    }

    private static IDomainEvent<DeviceAggregate, DeviceId, TEvent> WrapDevice<TEvent>(DeviceId id, TEvent e, int seq)
        where TEvent : IAggregateEvent<DeviceAggregate, DeviceId> =>
        new DomainEvent<DeviceAggregate, DeviceId, TEvent>(e, Metadata.Empty, DateTimeOffset.UtcNow, id, seq);

    private static RequestInput CreateInput(long userId = 0, long permAuthKeyId = 200L) => new(
        ConnectionId: "conn-1",
        ConnectionType: default,
        RequestId: Guid.NewGuid(),
        ObjectId: 0u,
        ReqMsgId: 1L,
        SeqNumber: 0,
        UserId: userId,
        AuthKeyId: 100L,
        PermAuthKeyId: permAuthKeyId,
        Layer: 237,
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

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
