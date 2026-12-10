using System.IO.Compression;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Schema;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Photos;
using MyTelegram.Schema.Stories;
using MyTelegram.Services.Services;

namespace MyTelegram.Services.Tests;

public sealed class CoreWrappersAndInfraTests
{
    [Fact]
    public void ObjectIdConsts_UpdatedLayer237ConstructorsMatchSchema()
    {
        var handlers = ObjectIdConsts.CommandServerHandlers;

        handlers.ShouldContainKey(new RequestEditAdmin().ConstructorId);
        handlers.ShouldContainKey(new RequestEditMessage().ConstructorId);
        handlers.ShouldContainKey(new RequestEditStory().ConstructorId);
        handlers.ShouldContainKey(new RequestForwardMessages().ConstructorId);
        handlers.ShouldContainKey(0x41d41adeu); // legacy ForwardMessages
        handlers.ShouldContainKey(new RequestMarkDialogUnread().ConstructorId);
        handlers.ShouldContainKey(new RequestSaveDraft().ConstructorId);
        handlers.ShouldContainKey(new RequestSendMedia().ConstructorId);
        handlers.ShouldContainKey(new RequestSendMessage().ConstructorId);
        handlers.ShouldContainKey(new RequestSendStory().ConstructorId);
        handlers.ShouldContainKey(new RequestToggleForum().ConstructorId);
        handlers.ShouldContainKey(new RequestToggleJoinRequest().ConstructorId);
        handlers.ShouldContainKey(new RequestUnpinAllMessages().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Channels.RequestUpdateColor().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Account.RequestUpdateColor().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Messages.RequestEditChatCreator().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Messages.RequestCreateForumTopic().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Messages.RequestEditForumTopic().ConstructorId);

        // Layer 237 updated/new command CIDs
        handlers.ShouldContainKey(new RequestJoinChannel().ConstructorId);
        handlers.ShouldContainKey(new RequestImportChatInvite().ConstructorId);
        handlers.ShouldContainKey(new RequestComposeMessageWithAI().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Bots.RequestSetCustomVerification().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Payments.RequestGetStarGiftWithdrawalUrl().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Account.RequestUploadWallPaper().ConstructorId);
        handlers.ShouldContainKey(new RequestAcceptUrlAuth().ConstructorId);
        handlers.ShouldContainKey(new RequestEditInlineBotMessage().ConstructorId);
        handlers.ShouldContainKey(new MyTelegram.Schema.Auth.RequestReportMissingCode().ConstructorId);

        ObjectIdConsts.InvokeAfterMsgId.ShouldBe(new RequestInvokeAfterMsg().ConstructorId);
    }

    [Fact]
    public void ForwardMessagesLegacy_RemovedAndOnlyCanonicalPlusLayerNRemain()
    {
        // ForwardMessagesLegacyHandler was removed in Layer 237; only LayerN and LatestLayer ForwardMessagesHandler remain.
        var messengerAsm = typeof(GroupCallDocument).Assembly;
        messengerAsm.GetTypes().Any(t => t.Name == "ForwardMessagesLegacyHandler").ShouldBeFalse();

        var handlers = messengerAsm.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IObjectHandler).IsAssignableFrom(t))
            .Where(t => t.Name.Contains("ForwardMessages", StringComparison.Ordinal))
            .ToList();

        handlers.Any(t => t.Namespace?.EndsWith("LayerN.Messages") == true && t.Name == "ForwardMessagesHandler").ShouldBeTrue();
        handlers.Any(t => t.Namespace?.EndsWith("LatestLayer.Messages") == true && t.Name == "ForwardMessagesHandler").ShouldBeTrue();
    }

    [Fact]
    public void LayerN_InitConnectionHandler_ExistsAndIsRegisteredAsObjectHandler()
    {
        var type = typeof(GroupCallDocument).Assembly
            .GetType("MyTelegram.Messenger.Handlers.LatestLayer.LayerN.InitConnectionHandler", throwOnError: true)!;
        typeof(IObjectHandler).IsAssignableFrom(type).ShouldBeTrue();
    }

    [Fact]
    public async Task InvokeAfterMsgProcessor_PropagatesRpcExceptionAndWakesMultipleWaiters()
    {
        var sentReplies = new System.Collections.Concurrent.ConcurrentBag<(RequestInfo Info, IObject Data)>();
        var bothDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(s => s.SendMessageToPeerAsync(It.IsAny<RequestInfo>(), It.IsAny<IObject>()))
            .Callback<RequestInfo, IObject>((info, data) =>
            {
                sentReplies.Add((info, data));
                if (sentReplies.Count >= 2)
                {
                    bothDone.TrySetResult();
                }
            })
            .Returns(Task.CompletedTask);

        var failingHandler = new Mock<IObjectHandler>();
        failingHandler.Setup(h => h.HandleAsync(It.IsAny<IRequestInput>(), It.IsAny<IObject>()))
            .ThrowsAsync(new RpcException(RpcErrors.RpcErrors400.PeerIdInvalid));

        var okHandler = new Mock<IObjectHandler>();
        okHandler.Setup(h => h.HandleAsync(It.IsAny<IRequestInput>(), It.IsAny<IObject>()))
            .ReturnsAsync(new TRpcResult { ReqMsgId = 202, Result = new TBoolTrue() });

        var query1 = new MyTelegram.Schema.Help.RequestGetConfig();
        var query2 = new MyTelegram.Schema.Help.RequestGetCdnConfig();

        var handlerHelper = new Mock<IHandlerHelper>();
        var fObj = failingHandler.Object;
        var oObj = okHandler.Object;
        handlerHelper.Setup(h => h.TryGetHandler(query1.ConstructorId, out fObj)).Returns(true);
        handlerHelper.Setup(h => h.TryGetHandler(query2.ConstructorId, out oObj)).Returns(true);

        var processor = new InvokeAfterMsgProcessor(
            handlerHelper.Object,
            sender.Object,
            NullLogger<InvokeAfterMsgProcessor>.Instance);

        var input1 = CreateInput(reqMsgId: 201, objectId: query1.ConstructorId);
        var input2 = CreateInput(reqMsgId: 202, objectId: query2.ConstructorId);

        // Two requests both waiting on the same prerequisite msgId=100.
        processor.Enqueue(100, input1, query1);
        processor.Enqueue(100, input2, query2);

        using var cts = new CancellationTokenSource();
        var loopTask = Task.Run(() => processor.ProcessAsync(cts.Token));
        await processor.AddCompletedReqMsgIdAsync(100);

        var completed = await Task.WhenAny(bothDone.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        cts.Cancel();
        try { await loopTask; } catch (OperationCanceledException) { }
        completed.ShouldBe(bothDone.Task, "Expected both waiting requests to be processed after msgId=100 completed");

        // Both waiters executed: first propagated RPC error as TRpcError (didn't hang!), second returned TBoolTrue.
        sentReplies.Count.ShouldBe(2);
        var errReply = sentReplies.Single(r => r.Info.ReqMsgId == 201).Data.ShouldBeOfType<TRpcResult>();
        var rpcErr = errReply.Result.ShouldBeOfType<TRpcError>();
        rpcErr.ErrorCode.ShouldBe(400);
        rpcErr.ErrorMessage.ShouldBe("PEER_ID_INVALID");

        var okReply = sentReplies.Single(r => r.Info.ReqMsgId == 202).Data.ShouldBeOfType<TRpcResult>();
        okReply.Result.ShouldBeOfType<TBoolTrue>();
    }

    [Fact]
    public async Task RpcAnswerStore_SupportsDropRunningDroppedUnknownResendAndState()
    {
        var store = new RpcAnswerStore(NullLogger<RpcAnswerStore>.Instance);
        const long authKey = 50001L;

        // Running request -> Drop returns Running, subsequent SaveAnswer returns false (suppressed).
        await store.MarkRunningAsync(authKey, 1001L);
        (await store.GetStateAsync(authKey, 1001L)).ShouldBe(RpcAnswerState.Running);
        var dropRunning = await store.TryDropAsync(authKey, 1001L);
        dropRunning.PreviousState.ShouldBe(RpcAnswerState.Running);
        (await store.SaveAnswerAsync(authKey, 1001L, 9001L, 1, new TBoolTrue().ToBytes())).ShouldBeFalse();

        // Completed request -> SaveAnswer, TryGetAsync returns cached bytes, GetStateAsync returns Completed, TryDropAsync returns Completed.
        var body = new TBoolTrue().ToBytes();
        (await store.SaveAnswerAsync(authKey, 1002L, responseMsgId: 9002L, seqNo: 7, body)).ShouldBeTrue();
        (await store.GetStateAsync(authKey, 1002L)).ShouldBe(RpcAnswerState.Completed);
        var cached = await store.TryGetAsync(authKey, 1002L);
        cached.ShouldNotBeNull();
        cached!.ResponseMsgId.ShouldBe(9002L);
        cached.SeqNo.ShouldBe(7);
        cached.PayloadBytes.ShouldBe(body);

        var dropped = await store.TryDropAsync(authKey, 1002L);
        dropped.PreviousState.ShouldBe(RpcAnswerState.Completed);
        dropped.ResponseMsgId.ShouldBe(9002L);
        dropped.SeqNo.ShouldBe(7);
        dropped.BytesLength.ShouldBe(body.Length);

        // Unknown request -> Unknown state & Unknown drop.
        (await store.GetStateAsync(authKey, 9999L)).ShouldBe(RpcAnswerState.Unknown);
        (await store.TryDropAsync(authKey, 9999L)).PreviousState.ShouldBe(RpcAnswerState.Unknown);
    }

    [Fact]
    public void NoUpdatesContext_AndGZipCompression_WorkCorrectly()
    {
        NoUpdatesContext.IsSuppressed.ShouldBeFalse();
        using (NoUpdatesContext.Enter(permAuthKeyId: 1234L, tempAuthKeyId: 5678L))
        {
            NoUpdatesContext.IsSuppressed.ShouldBeTrue();
            NoUpdatesContext.MatchesAuthKey(1234L).ShouldBeTrue();
            NoUpdatesContext.MatchesAuthKey(5678L).ShouldBeTrue();
            NoUpdatesContext.MatchesAuthKey(9999L).ShouldBeFalse();
        }
        NoUpdatesContext.IsSuppressed.ShouldBeFalse();

        // Large push payload (>1024 bytes) compresses into TGzipPacked with valid gzip bytes.
        var processor = new SessionMessageDataProcessor(
            new Mock<IEventBus>().Object,
            new GZipHelper());

        var compressible = new byte[4096];
        Array.Fill(compressible, (byte)'A');
        var packed = processor.CompressIfLargePush(compressible);
        packed.Length.ShouldBeLessThan(compressible.Length);

        var mem = packed;
        var gzipObj = mem.ToTObject<TGzipPacked>();
        using var ms = new MemoryStream(gzipObj.PackedData.ToArray());
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        gz.CopyTo(outMs);
        outMs.ToArray().ShouldBe(compressible);

        // Small payload (<=1024 bytes) stays uncompressed.
        var small = new byte[512];
        processor.CompressIfLargePush(small).Length.ShouldBe(512);
    }

    [Fact]
    public void BusinessConnectionRightsMap_IncludesPhotosStoriesAndReactions()
    {
        var mapType = typeof(GroupCallDocument).Assembly
            .GetType("MyTelegram.Messenger.Handlers.BusinessConnectionRightsMap", throwOnError: true)!;
        var getRule = mapType.GetMethod("GetRule", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        getRule.ShouldNotBeNull();

        bool CheckAllowed(IObject query, BusinessBotRightsItem rights)
        {
            var rule = getRule!.Invoke(null, [query]);
            rule.ShouldNotBeNull();
            var isAllowed = (Func<BusinessBotRightsItem, bool>)rule!.GetType().GetProperty("IsAllowed")!.GetValue(rule)!;
            return isAllowed(rights);
        }

        var empty = BusinessBotRightsItem.None;
        CheckAllowed(new RequestUploadProfilePhoto(), empty).ShouldBeFalse();
        CheckAllowed(new RequestUploadProfilePhoto(), empty with { EditProfilePhoto = true }).ShouldBeTrue();

        CheckAllowed(new RequestDeletePhotos(), empty).ShouldBeFalse();
        CheckAllowed(new RequestDeletePhotos(), empty with { EditProfilePhoto = true }).ShouldBeTrue();

        CheckAllowed(new RequestSendStory(), empty).ShouldBeFalse();
        CheckAllowed(new RequestSendStory(), empty with { ManageStories = true }).ShouldBeTrue();

        CheckAllowed(new RequestEditStory(), empty).ShouldBeFalse();
        CheckAllowed(new RequestEditStory(), empty with { ManageStories = true }).ShouldBeTrue();

        CheckAllowed(new MyTelegram.Schema.Messages.RequestSendReaction(), empty).ShouldBeFalse();
        CheckAllowed(new MyTelegram.Schema.Messages.RequestSendReaction(), empty with { Reply = true }).ShouldBeTrue();
    }

    private static IRequestInput CreateInput(long reqMsgId, uint objectId) =>
        new RequestInput("conn-1", MyTelegram.Abstractions.ConnectionType.Generic, Guid.NewGuid(), objectId, reqMsgId, 1, 42, 100, 100, Layers.LayerLatest, 0, DeviceType.Desktop, "127.0.0.1", 1, 100);
}
