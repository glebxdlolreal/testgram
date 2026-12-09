using System.Reflection;
using EventFlow;
using EventFlow.Commands;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Moq;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Schema;
using MyTelegram.Schema.Phone;
using MyTelegram.Services.Services;

namespace MyTelegram.Services.Tests.Phone;

public sealed class PhoneEnhancementsTests
{
    private const long AdminId = 10;
    private const long DonorAId = 20;
    private const long DonorBId = 30;
    private const long ChannelId = 500;
    private const long CallId = 9001;
    private const long AccessHash = 1234567;

    [Fact]
    public async Task SendGroupCallMessage_PaidCall_EnforcesPriceDebitsStarsCreditsChannelAndAggregatesDonors()
    {
        var db = PhoneTestFixtures.CreateDatabase(out var store);
        var sender = new CapturingObjectMessageSender();
        SeedCall(db, sendPaidStars: 50);

        // Seed donor A with 100 stars and donor B with 20 stars (too low).
        await db.GetCollection<StarsBalanceDocument>("star-balances").InsertManyAsync(
        [
            new StarsBalanceDocument { Id = ObjectId.GenerateNewId(), UserId = DonorAId, Balance = 100 },
            new StarsBalanceDocument { Id = ObjectId.GenerateNewId(), UserId = DonorBId, Balance = 20 }
        ]);

        // Non-admin Checker: AdminId can manage, DonorA/DonorB cannot.
        var adminChecker = CreateSelectiveAdminChecker(AdminId);

        var sendHandler = CreateHandler("SendGroupCallMessageHandler",
            db, NewIdGenerator(), new PeerHelper(), sender, adminChecker);
        var starsHandler = CreateHandler("GetGroupCallStarsHandler", db);

        // 1. Missing AllowPaidStars -> 403 ALLOW_PAYMENT_REQUIRED_50
        var exRequired = await Should.ThrowAsync<RpcException>(() => InvokeAsync(sendHandler, DonorAId,
            new RequestSendGroupCallMessage
            {
                Call = InputCall(),
                RandomId = 1,
                Message = new TTextWithEntities { Text = "hello", Entities = [] }
            }));
        exRequired.RpcError.ErrorCode.ShouldBe(403);
        exRequired.Message.ShouldBe("ALLOW_PAYMENT_REQUIRED_50");

        // 2. Unauthorized SendAs channel -> 400 SEND_AS_PEER_INVALID
        var exSendAs = await Should.ThrowAsync<RpcException>(() => InvokeAsync(sendHandler, DonorAId,
            new RequestSendGroupCallMessage
            {
                Call = InputCall(),
                RandomId = 2,
                AllowPaidStars = 50,
                SendAs = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 },
                Message = new TTextWithEntities { Text = "spoof", Entities = [] }
            }));
        exSendAs.Message.ShouldBe("SEND_AS_PEER_INVALID");

        // 3. Insufficient balance -> 400 BALANCE_TOO_LOW
        var exLow = await Should.ThrowAsync<RpcException>(() => InvokeAsync(sendHandler, DonorBId,
            new RequestSendGroupCallMessage
            {
                Call = InputCall(),
                RandomId = 3,
                AllowPaidStars = 50,
                Message = new TTextWithEntities { Text = "broke", Entities = [] }
            }));
        exLow.Message.ShouldBe("BALANCE_TOO_LOW");

        // 4. Paid message succeeds: debits 60 stars, credits channel revenue, records donor.
        var res = await InvokeAsync(sendHandler, DonorAId,
            new RequestSendGroupCallMessage
            {
                Call = InputCall(),
                RandomId = 4,
                AllowPaidStars = 60,
                Message = new TTextWithEntities { Text = "great stream!", Entities = [] }
            });
        var updates = res.ShouldBeOfType<TUpdates>();
        var msgUpdate = updates.Updates.OfType<TUpdateGroupCallMessage>().ShouldHaveSingleItem();
        ((TGroupCallMessage)msgUpdate.Message).PaidMessageStars.ShouldBe(60);

        // Verify balances and channel revenue.
        (await StarsBalanceHelper.GetBalanceAsync(db, DonorAId)).ShouldBe(40);
        var (chanCur, chanOverall) = await ChannelRevenueHelper.GetBalanceAsync(db, ChannelId, ChannelRevenueHelper.StarsCurrency);
        chanCur.ShouldBe(60);
        chanOverall.ShouldBe(60);

        // Verify GetGroupCallStars aggregates TotalStars and TopDonors with My/Top flags.
        var starsRes = (await InvokeAsync(starsHandler, DonorAId, new RequestGetGroupCallStars { Call = InputCall() }))
            .ShouldBeOfType<TGroupCallStars>();
        starsRes.TotalStars.ShouldBe(60);
        var donor = starsRes.TopDonors.ShouldHaveSingleItem().ShouldBeOfType<TGroupCallDonor>();
        donor.Stars.ShouldBe(60);
        donor.Top.ShouldBeTrue();
        donor.My.ShouldBeTrue();
        donor.PeerId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(DonorAId);
    }

    [Fact]
    public async Task ToggleGroupCallRecord_StartsStopsSfuAndDeliversRecordingToAdminSavedMessages()
    {
        var db = PhoneTestFixtures.CreateDatabase(out _);
        var sender = new CapturingObjectMessageSender();
        SeedCall(db);

        var sfu = new FakeGroupCallMediaServer { IsConfigured = true };
        var fakeOggBytes = new byte[] { 0x4F, 0x67, 0x67, 0x53, 0x00, 0x02, 0x11, 0x22, 0x33 };
        sfu.Recordings[$"rec-{CallId}-1"] = fakeOggBytes;

        var uploadedFiles = new List<(long FileId, byte[] Bytes)>();
        var storage = new Mock<IStoredFileStorage>();
        storage.Setup(s => s.UploadFileAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Callback<long, string, CancellationToken, string?>((id, path, _, _) => uploadedFiles.Add((id, File.ReadAllBytes(path))))
            .Returns(Task.CompletedTask);

        var mediaHelper = new Mock<IMediaHelper>();
        mediaHelper.Setup(m => m.SaveMediaAsync(It.IsAny<IInputMedia>(), It.IsAny<long>()))
            .ReturnsAsync((IMessageMedia?)null);

        var messageApp = new FakeMessageAppService();
        var fileRef = new Mock<IFileReferenceHelper>();
        fileRef.Setup(f => f.Create(It.IsAny<AccessHashType>(), It.IsAny<long>()))
            .Returns(new byte[] { 1, 2, 3, 4 });

        var publisher = new GroupCallRecordingPublisher(
            db,
            sfu,
            storage.Object,
            mediaHelper.Object,
            messageApp,
            new FakeAccessHashHelper2(),
            fileRef.Object,
            NullLogger<GroupCallRecordingPublisher>.Instance);

        var handler = CreateHandler("ToggleGroupCallRecordHandler",
            db, new PeerHelper(), sender, sfu, publisher);

        // Start recording -> calls SFU StartRecordingAsync.
        await InvokeAsync(handler, AdminId, new RequestToggleGroupCallRecord
        {
            Call = InputCall(),
            Start = true,
            Title = "Team Sync"
        });
        sfu.RecordingStarts.Count.ShouldBe(1);
        sfu.RecordingStarts[0].Title.ShouldBe("Team Sync");

        // Stop recording -> stops SFU, downloads bytes, uploads to storage, sends to Saved Messages, deletes SFU buffer.
        await InvokeAsync(handler, AdminId, new RequestToggleGroupCallRecord
        {
            Call = InputCall(),
            Start = false
        });
        sfu.RecordingStops.ShouldContain(CallId);
        sfu.RecordingDeletes.ShouldContain(x => x.CallId == CallId && x.RecordingId == $"rec-{CallId}-1");
        uploadedFiles.ShouldHaveSingleItem().Bytes.ShouldBe(fakeOggBytes);

        var sent = messageApp.SentMessages.ShouldHaveSingleItem();
        sent.ToPeer.PeerType.ShouldBe(PeerType.Self);
        sent.ToPeer.PeerId.ShouldBe(AdminId);
        var docMedia = sent.Media.ShouldBeOfType<TMessageMediaDocument>();
        var doc = docMedia.Document.ShouldBeOfType<TDocument>();
        doc.MimeType.ShouldBe("audio/ogg");
        doc.Size.ShouldBe(fakeOggBytes.Length);
    }

    [Fact]
    public async Task CreateConferenceCall_WithJoinAndSfu_AllocatesConnectionParsesSsrcAndValidatesBlock()
    {
        var db = PhoneTestFixtures.CreateDatabase(out var store);
        var sfu = new FakeGroupCallMediaServer { IsConfigured = true };
        var handler = CreateHandler("CreateConferenceCallHandler",
            NewIdGenerator(), db, new PeerHelper(), sfu);

        // Empty block when Join=true -> GROUPCALL_INVALID
        var badBlockEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, AdminId,
            new RequestCreateConferenceCall
            {
                Join = true,
                RandomId = 1001,
                Block = ReadOnlyMemory<byte>.Empty,
                Params = new TDataJSON { Data = "{\"ssrc\":424242}" }
            }));
        badBlockEx.Message.ShouldBe("GROUPCALL_INVALID");

        // Bad PublicKey length -> GROUPCALL_INVALID
        var badKeyEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(handler, AdminId,
            new RequestCreateConferenceCall
            {
                Join = true,
                RandomId = 1002,
                PublicKey = new byte[16],
                Block = new byte[] { 1, 2, 3, 4 },
                Params = new TDataJSON { Data = "{\"ssrc\":424242}" }
            }));
        badKeyEx.Message.ShouldBe("GROUPCALL_INVALID");

        // Valid Join=true allocates SFU connection, stores VideoEndpoint and parsed SSRC.
        var res = (await InvokeAsync(handler, AdminId,
            new RequestCreateConferenceCall
            {
                Join = true,
                RandomId = 1003,
                PublicKey = new byte[32],
                Block = new byte[] { 0xaa, 0xbb, 0xcc, 0xdd },
                Params = new TDataJSON { Data = "{\"ssrc\":424242}" }
            })).ShouldBeOfType<TUpdates>();

        sfu.Joins.Count.ShouldBe(1);
        res.Updates.OfType<TUpdateGroupCall>().ShouldHaveSingleItem();
        res.Updates.OfType<TUpdateGroupCallParticipants>().ShouldHaveSingleItem();
        res.Updates.OfType<TUpdateGroupCallConnection>().ShouldHaveSingleItem();

        var saved = BsonSerializer.Deserialize<GroupCallDocument>(store.Documents("group_calls").Single());
        var participant = saved.Participants.ShouldHaveSingleItem();
        participant.Source.ShouldBe(424242);
        participant.VideoEndpoint.ShouldBe($"endpoint-{AdminId}");
    }

    [Fact]
    public async Task JoinGroupCall_UnauthorizedConferenceThrowsGroupcallForbidden_UnknownSlugThrowsInviteHashExpired()
    {
        var db = PhoneTestFixtures.CreateDatabase(out _);
        var sender = new CapturingObjectMessageSender();
        db.GetCollection<GroupCallDocument>("group_calls").InsertOne(new GroupCallDocument
        {
            Id = CallId,
            CallId = CallId,
            AccessHash = AccessHash,
            CreatorId = AdminId,
            PeerId = AdminId,
            PeerType = (int)PeerType.User,
            Conference = true,
            Active = true,
            InviteHash = "validslug",
            Date = CurrentDate()
        });

        var joinHandler = CreateHandler("JoinGroupCallHandler", db, new PeerHelper(), sender);

        // Unauthorized user trying to join private conference by ID -> 403 GROUPCALL_FORBIDDEN (never null!)
        var forbiddenEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(joinHandler, DonorAId,
            new RequestJoinGroupCall
            {
                Call = InputCall(),
                JoinAs = new TInputPeerSelf(),
                Params = new TDataJSON { Data = "{\"ssrc\":55555}" }
            }));
        forbiddenEx.RpcError.ErrorCode.ShouldBe(403);
        forbiddenEx.Message.ShouldBe("GROUPCALL_FORBIDDEN");

        // Unknown / expired invite slug -> 400 INVITE_HASH_EXPIRED
        var expiredEx = await Should.ThrowAsync<RpcException>(() => InvokeAsync(joinHandler, DonorAId,
            new RequestJoinGroupCall
            {
                Call = new TInputGroupCallSlug { Slug = "expired-slug" },
                JoinAs = new TInputPeerSelf(),
                Params = new TDataJSON { Data = "{\"ssrc\":55556}" }
            }));
        expiredEx.Message.ShouldBe("INVITE_HASH_EXPIRED");
    }

    [Fact]
    public async Task PermissionsAndPerUserSendAs_EnforcedProperly()
    {
        var db = PhoneTestFixtures.CreateDatabase(out _);
        var sender = new CapturingObjectMessageSender();
        SeedCall(db, configure: c =>
        {
            c.Participants.Add(new GroupCallParticipantDoc { UserId = DonorAId, PeerId = DonorAId, PeerType = (int)PeerType.User, Source = 111 });
            c.Messages.Add(new GroupCallMessageDoc { Id = 1, FromPeerId = AdminId, FromPeerType = (int)PeerType.User, Text = "admin msg" });
            c.Messages.Add(new GroupCallMessageDoc { Id = 2, FromPeerId = DonorAId, FromPeerType = (int)PeerType.User, Text = "donor msg" });
        });

        var adminChecker = CreateSelectiveAdminChecker(AdminId);

        // 1. DeleteGroupCallMessages: non-admin cannot delete admin's message -> GROUPCALL_FORBIDDEN
        var delMsgsHandler = CreateHandler("DeleteGroupCallMessagesHandler", db, sender, adminChecker);
        var exDelOther = await Should.ThrowAsync<RpcException>(() => InvokeAsync(delMsgsHandler, DonorAId,
            new RequestDeleteGroupCallMessages { Call = InputCall(), Messages = [1] }));
        exDelOther.Message.ShouldBe("GROUPCALL_FORBIDDEN");

        // Non-admin CAN delete own message.
        await InvokeAsync(delMsgsHandler, DonorAId, new RequestDeleteGroupCallMessages { Call = InputCall(), Messages = [2] });

        // 2. DeleteGroupCallParticipantMessages: non-admin cannot delete another participant's messages.
        var delPartHandler = CreateHandler("DeleteGroupCallParticipantMessagesHandler", db, new PeerHelper(), sender, adminChecker);
        var exDelPart = await Should.ThrowAsync<RpcException>(() => InvokeAsync(delPartHandler, DonorAId,
            new RequestDeleteGroupCallParticipantMessages
            {
                Call = InputCall(),
                Participant = new TInputPeerUser { UserId = AdminId, AccessHash = 0 }
            }));
        exDelPart.Message.ShouldBe("GROUPCALL_FORBIDDEN");

        // 3. SaveDefaultGroupCallJoinAs: unauthorized channel JoinAs -> JOIN_AS_PEER_INVALID
        var saveJoinAs = CreateHandler("SaveDefaultGroupCallJoinAsHandler", new PeerHelper(), db, adminChecker);
        var exJoinAs = await Should.ThrowAsync<RpcException>(() => InvokeAsync(saveJoinAs, DonorAId,
            new RequestSaveDefaultGroupCallJoinAs
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 },
                JoinAs = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 }
            }));
        exJoinAs.Message.ShouldBe("JOIN_AS_PEER_INVALID");

        // 4. SaveDefaultSendAs: per-user isolation in group_call_user_send_as + auth check
        var saveSendAs = CreateHandler("SaveDefaultSendAsHandler", db, new PeerHelper(), adminChecker);
        var getCall = CreateHandler("GetGroupCallHandler", db, new PeerHelper());

        // Non-admin cannot save channel as SendAs.
        var exSaveSendAs = await Should.ThrowAsync<RpcException>(() => InvokeAsync(saveSendAs, DonorAId,
            new RequestSaveDefaultSendAs
            {
                Call = InputCall(),
                SendAs = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 }
            }));
        exSaveSendAs.Message.ShouldBe("SEND_AS_PEER_INVALID");

        // Admin saves channel as SendAs; DonorA still sees null (not admin's setting!).
        await InvokeAsync(saveSendAs, AdminId, new RequestSaveDefaultSendAs
        {
            Call = InputCall(),
            SendAs = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 }
        });
        var adminView = (await InvokeAsync(getCall, AdminId, new RequestGetGroupCall { Call = InputCall(), Limit = 10 }))
            .ShouldBeOfType<MyTelegram.Schema.Phone.TGroupCall>();
        ((MyTelegram.Schema.TGroupCall)adminView.Call).DefaultSendAs.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(ChannelId);

        var donorView = (await InvokeAsync(getCall, DonorAId, new RequestGetGroupCall { Call = InputCall(), Limit = 10 }))
            .ShouldBeOfType<MyTelegram.Schema.Phone.TGroupCall>();
        ((MyTelegram.Schema.TGroupCall)donorView.Call).DefaultSendAs.ShouldBeNull();
    }

    [Fact]
    public async Task SaveCallLog_StoresUploadedBytesFromFileParts()
    {
        var db = PhoneTestFixtures.CreateDatabase(out var store);
        db.GetCollection<CallSessionDocument>("call_sessions").InsertOne(new CallSessionDocument
        {
            Id = CallId,
            CallId = CallId,
            AccessHash = AccessHash,
            CallerAccessHash = AccessHash,
            CallerId = AdminId,
            CalleeId = DonorAId,
            State = CallSessionStates.Discarded,
            Date = CurrentDate()
        });

        var payload = System.Text.Encoding.UTF8.GetBytes("{\"webrtc\":\"ok\",\"rtt_ms\":28}");
        await db.GetCollection<BsonDocument>("file_parts").InsertOneAsync(new BsonDocument
        {
            ["UserId"] = AdminId,
            ["FileId"] = 7777L,
            ["FilePart"] = 0,
            ["Size"] = payload.Length,
            ["Bytes"] = new BsonBinaryData(payload)
        });

        var handler = CreateHandler("SaveCallLogHandler", db);
        var result = await InvokeAsync(handler, AdminId, new RequestSaveCallLog
        {
            Peer = new TInputPhoneCall { Id = CallId, AccessHash = AccessHash },
            File = new TInputFile { Id = 7777L, Parts = 1, Name = "call.log", Md5Checksum = "abc" }
        });
        result.ShouldBeOfType<TBoolTrue>();

        var storedLog = await db.GetCollection<CallLogDocument>("call_logs")
            .Find(d => d.CallId == CallId && d.UserId == AdminId)
            .FirstOrDefaultAsync();
        storedLog.ShouldNotBeNull();
        storedLog!.Bytes.ShouldBe(payload);
        storedLog.FileName.ShouldBe("call.log");
        store.Count("file_parts").ShouldBe(0);
    }

    [Fact]
    public async Task ConferenceInviteAndDecline_PersistServiceMessagesAndUpdates()
    {
        var db = PhoneTestFixtures.CreateDatabase(out _);
        db.GetCollection<GroupCallDocument>("group_calls").InsertOne(new GroupCallDocument
        {
            Id = CallId,
            CallId = CallId,
            AccessHash = AccessHash,
            CreatorId = AdminId,
            PeerId = AdminId,
            PeerType = (int)PeerType.User,
            Conference = true,
            Active = true,
            Date = CurrentDate()
        });

        var sender = new CapturingObjectMessageSender();
        var messageApp = new FakeMessageAppService();
        var publishedCommands = new List<object>();
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<ICommand<UpdatesAggregate, UpdatesId, global::EventFlow.Aggregates.ExecutionResults.IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((cmd, _) => publishedCommands.Add(cmd))
            .ReturnsAsync(global::EventFlow.Aggregates.ExecutionResults.ExecutionResult.Success());

        var ptsHelper = new Mock<IPtsHelper>();
        var pts = 0;
        ptsHelper.Setup(p => p.GetCachedPts(It.IsAny<long>())).Returns(() => pts);
        ptsHelper.Setup(p => p.IncrementPtsAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>()))
            .ReturnsAsync(() => ++pts);

        var inviteHandler = CreateHandler("InviteConferenceCallParticipantHandler",
            db, new PeerHelper(), NewIdGenerator(), sender, messageApp, ptsHelper.Object, commandBus.Object);

        await InvokeAsync(inviteHandler, AdminId, new RequestInviteConferenceCallParticipant
        {
            Call = InputCall(),
            UserId = new TInputUser { UserId = DonorAId, AccessHash = 0 },
            Video = true
        });

        messageApp.SentMessages.Count.ShouldBe(1);
        messageApp.SentMessages[0].MessageAction.ShouldBeOfType<TMessageActionConferenceCall>().CallId.ShouldBe(CallId);
        publishedCommands.OfType<CreateUpdatesCommand>().Count().ShouldBe(2);

        var msgId = messageApp.SentMessages[0].MessageId!.Value;
        var declineHandler = CreateHandler("DeclineConferenceCallInviteHandler",
            db, ptsHelper.Object, sender, messageApp, commandBus.Object);

        await InvokeAsync(declineHandler, DonorAId, new RequestDeclineConferenceCallInvite { MsgId = msgId });
        messageApp.SentMessages.Count.ShouldBe(2);
        messageApp.SentMessages[1].MessageAction.ShouldBeOfType<TMessageActionConferenceCall>().Missed.ShouldBeTrue();
        publishedCommands.OfType<CreateUpdatesCommand>().Count().ShouldBe(4);
    }

    [Fact]
    public async Task ScheduledGroupCallService_AutoStartsDueCallsAndNotifiesSubscribers()
    {
        var db = PhoneTestFixtures.CreateDatabase(out _);
        var sender = new CapturingObjectMessageSender();
        var messageApp = new FakeMessageAppService();
        var now = CurrentDate();

        SeedCall(db, configure: c =>
        {
            c.ScheduleDate = now - 5;
            c.ScheduleStartSubscriberIds.Add(DonorAId);
            c.ScheduleStartSubscriberIds.Add(DonorBId);
        });

        var svc = new ScheduledGroupCallService(
            db,
            new PeerHelper(),
            sender,
            messageApp,
            NullLogger<ScheduledGroupCallService>.Instance);

        var started = await svc.ProcessDueAsync();
        started.ShouldBe(1);

        var call = await db.GetCollection<GroupCallDocument>("group_calls").Find(c => c.CallId == CallId).FirstOrDefaultAsync();
        call.ScheduleDate.ShouldBeNull();
        call.ScheduleStartSubscriberIds.ShouldBeEmpty();

        messageApp.SentMessages.ShouldHaveSingleItem().MessageAction.ShouldBeOfType<TMessageActionGroupCall>();
        sender.PushesToUser(DonorAId).ShouldNotBeEmpty();
        sender.PushesToUser(DonorBId).ShouldNotBeEmpty();

        // Running again is a no-op (idempotent).
        (await svc.ProcessDueAsync()).ShouldBe(0);
    }

    [Fact]
    public void QualityMuxer_RtmpHelper_AndTcpReflector_WorkAsSpecified()
    {
        // Video quality profiles
        var resolveMethod = typeof(GroupCallStreamPartMuxer).GetMethod("ResolveQualityProfile", BindingFlags.Static | BindingFlags.NonPublic)!;
        var low = ((int MaxHeight, int[] BitratesKbps))resolveMethod.Invoke(null, [0])!;
        var med = ((int MaxHeight, int[] BitratesKbps))resolveMethod.Invoke(null, [1])!;
        var high = ((int MaxHeight, int[] BitratesKbps))resolveMethod.Invoke(null, [2])!;
        low.MaxHeight.ShouldBe(360);
        med.MaxHeight.ShouldBe(720);
        high.MaxHeight.ShouldBe(1080);

        // No hardcoded xie.su default in options or RTMP helper
        var defaultOpts = new MyTelegramMessengerServerOptions();
        defaultOpts.RtmpStreamUrl.ShouldNotContain("xie.su");
        defaultOpts.RtmpStreamUrl.ShouldBeEmpty();

        // Reflector Tcp flag propagates to TPhoneConnection
        var connections = new TVector<IPhoneConnection>();
        PhoneCallConnections.AddReflectors(
            connections,
            [new CallReflectorConfig { Ip = "203.0.113.10", Port = 599, Id = 42, Tcp = true }],
            new byte[16]);
        var conn = connections.ShouldHaveSingleItem().ShouldBeOfType<TPhoneConnection>();
        conn.Tcp.ShouldBeTrue();
        conn.Port.ShouldBe(599);
    }

    private static TInputGroupCall InputCall() => new() { Id = CallId, AccessHash = AccessHash };

    private static void SeedCall(IMongoDatabase db, long? sendPaidStars = null, Action<GroupCallDocument>? configure = null)
    {
        var doc = new GroupCallDocument
        {
            Id = CallId,
            CallId = CallId,
            AccessHash = AccessHash,
            CreatorId = AdminId,
            PeerId = ChannelId,
            PeerType = (int)PeerType.Channel,
            Active = true,
            MessagesEnabled = true,
            SendPaidMessagesStars = sendPaidStars,
            Version = 1,
            Date = CurrentDate()
        };
        configure?.Invoke(doc);
        db.GetCollection<GroupCallDocument>("group_calls").InsertOne(doc);
    }

    private static IChannelAdminRightsChecker CreateSelectiveAdminChecker(params long[] adminUserIds)
    {
        var admins = adminUserIds.ToHashSet();
        var mock = new Mock<IChannelAdminRightsChecker>();
        mock.Setup(x => x.HasChatAdminRightAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<Func<ChatAdminRights, bool>>()))
            .ReturnsAsync((long _, long userId, Func<ChatAdminRights, bool> _) => admins.Contains(userId));
        mock.Setup(x => x.CheckAdminRightAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<Func<ChatAdminRights, bool>>(), It.IsAny<RpcError?>()))
            .Returns((long _, long userId, Func<ChatAdminRights, bool> _, RpcError? err) =>
            {
                if (!admins.Contains(userId))
                {
                    (err ?? RpcErrors.RpcErrors400.ChatAdminRequired).ThrowRpcError();
                }

                return Task.CompletedTask;
            });
        return mock.Object;
    }

    private static int CurrentDate() => (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static IIdGenerator NewIdGenerator()
    {
        var next = 1000;
        long nextLong = 1000;
        var mock = new Mock<IIdGenerator>();
        mock.Setup(x => x.NextIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref next));
        mock.Setup(x => x.NextLongIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref nextLong));
        return mock.Object;
    }

    private static object CreateHandler(string handlerTypeName, params object[] args)
    {
        var assembly = typeof(GroupCallDocument).Assembly;
        var type = assembly.GetType($"MyTelegram.Messenger.Handlers.LatestLayer.Phone.{handlerTypeName}", throwOnError: true)!;
        return PhoneTestFixtures.CreateGroupCallHandler(type, args);
    }

    private static async Task<IObject> InvokeAsync(object handler, long userId, IObject request)
    {
        var method = handler.GetType().GetMethod("HandleAsync", [typeof(IRequestInput), typeof(IObject)])!;
        var input = PhoneTestFixtures.RequestInput(userId).Build();
        object taskObj;
        try
        {
            taskObj = method.Invoke(handler, [input, request])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }

        var result = await (Task<IObject>)taskObj;
        return ((TRpcResult)result).Result;
    }
}
