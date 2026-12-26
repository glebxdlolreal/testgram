using System.Text;
using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.Responses;
using MyTelegram.Converters.Responses.Interfaces;
using MyTelegram.Converters.Responses.LatestLayer;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Sagas;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.QueryServer.DomainEventHandlers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.GeoLive;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Messenger.Services.TopPeers;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using Shouldly;

namespace MyTelegram.Messenger.Tests.PaidMedia;

/// <summary>
/// Unit and Mongo-backed tests for <a href="https://corefork.telegram.org/api/paid-media">Telegram Paid Media</a>:
/// limits, media validation, stripped previews, one-shot payment forms, atomic double-spend protection,
/// broadcast-channel vs. bot revenue routing, TDLib transaction shape, bot updates, refunds, forwarding,
/// scheduled price editing, batch/live reveal, push keys, layer conversion, and <c>getMessageEditData</c>.
/// </summary>
public class PaidMediaTests
{
    private const long CreatorId = 2_010_001;
    private const long AdminId = 2_010_002;
    private const long BuyerId = 2_010_003;
    private const long StrangerId = 2_010_004;
    private const long BotId = 600_000_000_001;
    private const long AffiliateUserId = 2_010_009;
    private const long BroadcastChannelId = 800_000_100_001;
    private const long SupergroupId = 800_000_100_002;
    private const long MonoforumId = 800_000_100_003;

    private static IRequestInput RequestInput(long userId, long permAuthKeyId = 999L, int layer = 222)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(permAuthKeyId);
        mock.SetupGet(x => x.AuthKeyId).Returns(permAuthKeyId);
        mock.SetupGet(x => x.Layer).Returns(layer);
        mock.SetupGet(x => x.ReqMsgId).Returns(12345L);
        return mock.Object;
    }

    private static TMessageMediaPhoto SamplePhoto(long id = 101, int w = 800, int h = 600, bool spoiler = false, int? ttl = null) =>
        new()
        {
            Spoiler = spoiler,
            TtlSeconds = ttl,
            Photo = new TPhoto
            {
                Id = id,
                AccessHash = 11,
                FileReference = new byte[] { 1, 2, 3 },
                Date = 1_700_000_000,
                DcId = 2,
                Sizes = new TVector<IPhotoSize>(new TPhotoSize { Type = "y", W = w, H = h, Size = 12345 })
            }
        };

    private static TMessageMediaDocument SampleVideo(long id = 202, int w = 1280, int h = 720, double duration = 12.2,
        bool round = false, bool animated = false, bool spoiler = false, int? ttl = null)
    {
        var attrs = new TVector<IDocumentAttribute>
        {
            new TDocumentAttributeVideo { W = w, H = h, Duration = duration, RoundMessage = round }
        };
        if (animated)
        {
            attrs.Add(new TDocumentAttributeAnimated());
        }

        return new TMessageMediaDocument
        {
            Video = !animated && !round,
            Round = round,
            Spoiler = spoiler,
            TtlSeconds = ttl,
            Document = new TDocument
            {
                Id = id,
                AccessHash = 22,
                FileReference = new byte[] { 4, 5, 6 },
                Date = 1_700_000_000,
                MimeType = "video/mp4",
                Size = 54321,
                DcId = 2,
                Attributes = attrs
            }
        };
    }

    private static TInputMediaPhoto SampleInputPhoto(long id = 101, int? ttl = null) =>
        new()
        {
            Id = new TInputPhoto { Id = id, AccessHash = 11, FileReference = new byte[] { 1, 2, 3 } },
            TtlSeconds = ttl
        };

    private static IChannelReadModel MockChannel(
        long channelId,
        bool broadcast,
        bool isMonoforum = false,
        long creatorId = CreatorId,
        params (long UserId, bool PostMessages, bool EditMessages)[] admins)
    {
        var channel = new Mock<IChannelReadModel>(MockBehavior.Loose);
        channel.SetupGet(c => c.ChannelId).Returns(channelId);
        channel.SetupGet(c => c.Broadcast).Returns(broadcast);
        channel.SetupGet(c => c.IsMonoforum).Returns(isMonoforum);
        channel.SetupGet(c => c.CreatorId).Returns(creatorId);
        channel.SetupGet(c => c.AdminList).Returns(
            admins.Select(a => new ChatAdmin(
                creatorId,
                true,
                a.UserId,
                new ChatAdminRights { PostMessages = a.PostMessages, EditMessages = a.EditMessages },
                string.Empty)).ToList());
        return channel.Object;
    }

    private static Mock<IQueryProcessor> CreateQueries(
        IChannelReadModel? broadcastChannel = null,
        IChannelReadModel? supergroup = null,
        IChannelReadModel? monoforum = null)
    {
        var queries = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetUserByIdQuery q, CancellationToken _) =>
            {
                var u = new Mock<IUserReadModel>(MockBehavior.Loose);
                u.SetupGet(x => x.UserId).Returns(q.UserId);
                u.SetupGet(x => x.Bot).Returns(q.UserId == BotId);
                u.SetupGet(x => x.FirstName).Returns(q.UserId == BotId ? "TestBot" : $"User{q.UserId}");
                return u.Object;
            });

        var bc = broadcastChannel ?? MockChannel(BroadcastChannelId, broadcast: true, admins: (AdminId, true, true));
        var sg = supergroup ?? MockChannel(SupergroupId, broadcast: false, admins: (AdminId, true, true));
        var mf = monoforum ?? MockChannel(MonoforumId, broadcast: false, isMonoforum: true, admins: (AdminId, true, true));

        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetChannelByIdQuery q, CancellationToken _) =>
                q.ChannelId == BroadcastChannelId ? bc :
                q.ChannelId == SupergroupId ? sg :
                q.ChannelId == MonoforumId ? mf : null);

        return queries;
    }

    private static PaidMediaService CreateService(
        IMongoDatabase db,
        Mock<IQueryProcessor>? queries = null,
        Mock<IMediaHelper>? mediaHelper = null,
        Mock<IObjectMessageSender>? objectSender = null,
        Mock<IBotUpdatesSender>? botUpdatesSender = null,
        IAppConfigHelper? appConfig = null)
    {
        queries ??= CreateQueries();
        mediaHelper ??= new Mock<IMediaHelper>(MockBehavior.Loose);
        mediaHelper.Setup(m => m.SaveMediaAsync(It.IsAny<IInputMedia>(), It.IsAny<long>()))
            .ReturnsAsync((IInputMedia input, long _) => input switch
            {
                TInputMediaPhoto or TInputMediaUploadedPhoto or TInputMediaPhotoExternal => SamplePhoto(),
                TInputMediaDocument or TInputMediaUploadedDocument or TInputMediaDocumentExternal => SampleVideo(),
                _ => null
            });

        objectSender ??= new Mock<IObjectMessageSender>(MockBehavior.Loose);
        botUpdatesSender ??= new Mock<IBotUpdatesSender>(MockBehavior.Loose);
        var userConverter = new Mock<IUserConverterService>(MockBehavior.Loose);
        userConverter.Setup(u => u.ToUser(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IUserReadModel>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns((IRequestWithAccessHashKeyId _, IUserReadModel u, IReadOnlyCollection<IPhotoReadModel>? _,
                    IContactReadModel? _, IContactReadModel? _, IReadOnlyCollection<IPrivacyReadModel>? _) =>
                new TUser { Id = u.UserId, Bot = u.Bot, FirstName = u.FirstName });

        var stickerRecorder = new Mock<IAttachedStickerRecorder>(MockBehavior.Loose);
        stickerRecorder.Setup(s => s.ProcessAsync(It.IsAny<IInputMedia?>(), It.IsAny<IMessageMedia?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IInputMedia? _, IMessageMedia? saved, CancellationToken _) => saved);

        var mediaResponse = new Mock<IMessageMediaResponseService>(MockBehavior.Loose);
        mediaResponse.Setup(r => r.ToLayeredData(It.IsAny<IMessageMedia?>(), It.IsAny<int>()))
            .Returns((IMessageMedia? m, int _) => m);

        return new PaidMediaService(
            db,
            new PeerHelper(),
            mediaHelper.Object,
            queries.Object,
            appConfig ?? new AppConfigHelper(),
            objectSender.Object,
            userConverter.Object,
            botUpdatesSender.Object,
            stickerRecorder.Object,
            mediaResponse.Object,
            NullLogger<PaidMediaService>.Instance);
    }

    private static async Task<string> ErrorOf(Func<Task> action)
    {
        var ex = await Should.ThrowAsync<RpcException>(action);
        return ex.RpcError.Message;
    }

    [Fact]
    public void AppConfig_Exposes_StarsPaidPostAmountMax_25000()
    {
        var helper = new AppConfigHelper();
        var config = helper.GetAppConfig().ShouldBeOfType<TJsonObject>();
        var entry = config.Value.FirstOrDefault(v => v.Key == "stars_paid_post_amount_max");
        entry.ShouldNotBeNull();
        entry.Value.ShouldBeOfType<TJsonNumber>().Value.ShouldBe(25000);
    }

    [Fact]
    public void ToPreview_AlwaysUsesPhotoStrippedSize_AndSetsVideoDurationOnlyForVideos()
    {
        var photoPreview = PaidMediaHelper.ToPreview(SamplePhoto(w: 800, h: 600)).ShouldBeOfType<TMessageExtendedMediaPreview>();
        photoPreview.W.ShouldBe(800);
        photoPreview.H.ShouldBe(600);
        photoPreview.VideoDuration.ShouldBeNull();
        photoPreview.Thumb.ShouldBeOfType<TPhotoStrippedSize>().Type.ShouldBe("i");

        var videoPreview = PaidMediaHelper.ToPreview(SampleVideo(w: 1280, h: 720, duration: 0.4)).ShouldBeOfType<TMessageExtendedMediaPreview>();
        videoPreview.W.ShouldBe(1280);
        videoPreview.H.ShouldBe(720);
        videoPreview.VideoDuration.ShouldBe(1);
        videoPreview.Thumb.ShouldBeOfType<TPhotoStrippedSize>().Type.ShouldBe("i");

        var zeroDimPreview = PaidMediaHelper.ToPreview(SamplePhoto(w: 0, h: 0)).ShouldBeOfType<TMessageExtendedMediaPreview>();
        zeroDimPreview.W.ShouldBeNull();
        zeroDimPreview.H.ShouldBeNull();
    }

    [Fact]
    public void AllowedMediaValidation_AcceptsOnlyPhotosAndPlainVideos()
    {
        PaidMediaHelper.IsAllowedInputMedia(SampleInputPhoto()).ShouldBeTrue();
        PaidMediaHelper.IsAllowedInputMedia(SampleInputPhoto(ttl: 10)).ShouldBeFalse();

        PaidMediaHelper.IsAllowedInputMedia(new TInputMediaUploadedDocument
        {
            File = new TInputFile { Id = 1, Name = "clip.mp4", Parts = 1, Md5Checksum = "" },
            MimeType = "video/mp4",
            NosoundVideo = true,
            Attributes = [new TDocumentAttributeVideo { W = 640, H = 480, Duration = 5 }]
        }).ShouldBeTrue();

        // Animated GIF document is forbidden in paid media (tweb paidMediaGif.test.ts).
        PaidMediaHelper.IsAllowedInputMedia(new TInputMediaUploadedDocument
        {
            File = new TInputFile { Id = 2, Name = "anim.mp4", Parts = 1, Md5Checksum = "" },
            MimeType = "video/mp4",
            Attributes = [new TDocumentAttributeVideo { W = 640, H = 480, Duration = 5 }, new TDocumentAttributeAnimated()]
        }).ShouldBeFalse();

        // Generic PDF / force-file / audio / round video note are forbidden.
        PaidMediaHelper.IsAllowedInputMedia(new TInputMediaUploadedDocument
        {
            File = new TInputFile { Id = 3, Name = "doc.pdf", Parts = 1, Md5Checksum = "" },
            MimeType = "application/pdf",
            Attributes = [new TDocumentAttributeFilename { FileName = "doc.pdf" }]
        }).ShouldBeFalse();

        PaidMediaHelper.IsAllowedInputMedia(new TInputMediaUploadedDocument
        {
            File = new TInputFile { Id = 4, Name = "round.mp4", Parts = 1, Md5Checksum = "" },
            MimeType = "video/mp4",
            Attributes = [new TDocumentAttributeVideo { W = 384, H = 384, Duration = 5, RoundMessage = true }]
        }).ShouldBeFalse();

        PaidMediaHelper.IsAllowedSavedMedia(SamplePhoto()).ShouldBeTrue();
        PaidMediaHelper.IsAllowedSavedMedia(SamplePhoto(ttl: 5)).ShouldBeFalse();
        PaidMediaHelper.IsAllowedSavedMedia(SampleVideo()).ShouldBeTrue();
        PaidMediaHelper.IsAllowedSavedMedia(SampleVideo(animated: true)).ShouldBeFalse();
        PaidMediaHelper.IsAllowedSavedMedia(SampleVideo(round: true)).ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task PrepareForSend_EnforcesLimits_PeerRules_AndPayload()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = CreateService(mongo.Database);
        var bc = MockChannel(BroadcastChannelId, broadcast: true, admins: (AdminId, true, true));
        var sg = MockChannel(SupergroupId, broadcast: false, admins: (AdminId, true, true));
        var mf = MockChannel(MonoforumId, broadcast: false, isMonoforum: true, admins: (AdminId, true, true));

        // Regular user in PM / supergroup / monoforum => EXTENDED_MEDIA_PEER_INVALID
        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.User, BuyerId), null, CreatorId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_PEER_INVALID");

        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, SupergroupId), sg, SupergroupId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_PEER_INVALID");

        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, MonoforumId), mf, MonoforumId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_PEER_INVALID");

        // Regular user without PostMessages in broadcast channel => CHAT_WRITE_FORBIDDEN
        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(StrangerId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId), bc, BroadcastChannelId, () => Task.FromResult(1))))
            .ShouldBe("CHAT_WRITE_FORBIDDEN");

        // Stars amount bounds: 0 and 25001 rejected; 25000 accepted
        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 0, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId), bc, BroadcastChannelId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_AMOUNT_INVALID");

        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 25001, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId), bc, BroadcastChannelId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_AMOUNT_INVALID");

        var maxOk = await service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 25000, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId), bc, BroadcastChannelId, () => Task.FromResult(10));
        maxOk.Document.StarsAmount.ShouldBe(25000);
        maxOk.Document.IsChannelPost.ShouldBeTrue();

        // Empty extended_media => EXTENDED_MEDIA_EMPTY; 11 items => EXTENDED_MEDIA_INVALID
        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [] },
            new Peer(PeerType.Channel, BroadcastChannelId), bc, BroadcastChannelId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_EMPTY");

        var elevenItems = new TVector<IInputMedia>(Enumerable.Range(1, 11).Select(i => (IInputMedia)SampleInputPhoto(i)));
        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = elevenItems },
            new Peer(PeerType.Channel, BroadcastChannelId), bc, BroadcastChannelId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_INVALID");

        // Regular user cannot set payload; bot payload > 128 bytes rejected
        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()], Payload = "secret" },
            new Peer(PeerType.Channel, BroadcastChannelId), bc, BroadcastChannelId, () => Task.FromResult(1))))
            .ShouldBe("EXTENDED_MEDIA_INVALID");

        (await ErrorOf(() => service.PrepareForSendAsync(
            RequestInput(BotId),
            new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()], Payload = new string('a', 129) },
            new Peer(PeerType.User, BuyerId), null, BotId, () => Task.FromResult(1))))
            .ShouldBe("INVOICE_PAYLOAD_INVALID");

        // Bot CAN send paid media in a private chat with valid <=128-byte payload
        var botPrepared = await service.PrepareForSendAsync(
            RequestInput(BotId),
            new TInputMediaPaidMedia { StarsAmount = 50, ExtendedMedia = [SampleInputPhoto()], Payload = "order-42" },
            new Peer(PeerType.User, BuyerId), null, BotId, () => Task.FromResult(77));
        botPrepared.Document.IsChannelPost.ShouldBeFalse();
        botPrepared.Document.Payload.ShouldBe("order-42");
        botPrepared.Document.SellerUserId.ShouldBe(BotId);
    }

    [Fact]
    public async Task UploadMedia_And_SendMultiMedia_Reject_InputMediaPaidMedia()
    {
        var uploadHandler = new UploadMediaHandler(
            Mock.Of<IMediaHelper>(),
            Mock.Of<IAttachedStickerRecorder>(),
            Mock.Of<IPremiumLimitGuard>());

        (await ErrorOf(() => uploadHandler.HandleAsync(RequestInput(CreatorId), new RequestUploadMedia
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            Media = new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()] }
        }))).ShouldBe("MEDIA_INVALID");

        var multiHandler = new SendMultiMediaHandler(
            Mock.Of<IMessageAppService>(),
            Mock.Of<IMediaHelper>(),
            new PeerHelper(),
            Mock.Of<IRandomHelper>(),
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IMongoDatabase>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IMessageEffectAppService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<MyTelegram.Messenger.Services.Gifs.ISentGifProcessor>(),
            Mock.Of<MyTelegram.Messenger.Services.Stickers.ISentStickerProcessor>(),
            Mock.Of<IAttachedStickerRecorder>(),
            Mock.Of<IFileReferenceHelper>(),
            Mock.Of<IPremiumLimitGuard>(),
            Mock.Of<IBotBroadcastLimiter>());

        (await ErrorOf(() => multiHandler.HandleAsync(RequestInput(CreatorId), new RequestSendMultiMedia
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            MultiMedia =
            [
                new TInputSingleMedia
                {
                    Media = new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [SampleInputPhoto()] },
                    Message = "",
                    RandomId = 1
                }
            ]
        }))).ShouldBe("EXTENDED_MEDIA_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task ChannelPaidMedia_FormValidation_Purchase_Concurrency_And_TdlibTransactionShape()
    {
        using var mongo = EmbeddedMongoServer.Start();
        // Bot is an admin in the broadcast channel and posts paid media there:
        // per Bot API sendPaidMedia, revenue MUST go to the channel, NOT the bot, and no bot update is sent.
        var bc = MockChannel(BroadcastChannelId, broadcast: true, admins: [(AdminId, true, true), (BotId, true, true)]);
        var queries = CreateQueries(broadcastChannel: bc);
        var botSender = new Mock<IBotUpdatesSender>(MockBehavior.Loose);
        var objectSender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        var service = CreateService(mongo.Database, queries: queries, objectSender: objectSender, botUpdatesSender: botSender);

        var prepared = await service.PrepareForSendAsync(
            RequestInput(BotId),
            new TInputMediaPaidMedia { StarsAmount = 75, ExtendedMedia = [SampleInputPhoto()], Payload = "ignored-in-channel" },
            new Peer(PeerType.Channel, BroadcastChannelId),
            bc,
            BroadcastChannelId,
            () => Task.FromResult(500));
        await service.SaveDocumentAsync(prepared.Document);

        prepared.Document.IsChannelPost.ShouldBeTrue();
        prepared.Document.Payload.ShouldBeNull();

        var invoice = new TInputInvoiceMessage
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            MsgId = 500
        };

        // Admin and creator already have access -> MEDIA_ALREADY_PAID on getPaymentForm
        (await ErrorOf(() => service.TryBuildPaymentFormAsync(RequestInput(AdminId), invoice)))
            .ShouldBe("MEDIA_ALREADY_PAID");
        (await ErrorOf(() => service.TryBuildPaymentFormAsync(RequestInput(CreatorId), invoice)))
            .ShouldBe("MEDIA_ALREADY_PAID");

        // Buyer fetches payment form
        var form = (await service.TryBuildPaymentFormAsync(RequestInput(BuyerId), invoice))
            .ShouldBeOfType<TPaymentFormStars>();
        form.BotId.ShouldBe(MyTelegramConsts.NotificationServiceUserId);
        form.Users.ShouldNotBeEmpty();
        form.Invoice.ShouldBeOfType<TInvoice>().Currency.ShouldBe("XTR");

        // Form errors: form_id == 0, unknown form_id, price mismatch
        (await ErrorOf(() => service.PayAsync(RequestInput(BuyerId), 0, invoice)))
            .ShouldBe("FORM_ID_EMPTY");
        (await ErrorOf(() => service.PayAsync(RequestInput(BuyerId), 999999999L, invoice)))
            .ShouldBe("FORM_EXPIRED");

        // Balance too low rolls back claim and releases form so buyer can top up and retry
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BuyerId, 50);
        (await ErrorOf(() => service.PayAsync(RequestInput(BuyerId), form.FormId, invoice)))
            .ShouldBe("BALANCE_TOO_LOW");
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BuyerId)).ShouldBe(50);

        // Top up and purchase concurrently with two valid forms -> only ONE succeeds, second gets MEDIA_ALREADY_PAID
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BuyerId, 200); // total 250
        var form2 = (await service.TryBuildPaymentFormAsync(RequestInput(BuyerId), invoice))
            .ShouldBeOfType<TPaymentFormStars>();

        var t1 = Task.Run(async () =>
        {
            try { return (Result: await service.PayAsync(RequestInput(BuyerId), form.FormId, invoice), Err: (string?)null); }
            catch (RpcException ex) { return (Result: (IPaymentResult?)null, Err: ex.RpcError.Message); }
        });
        var t2 = Task.Run(async () =>
        {
            try { return (Result: await service.PayAsync(RequestInput(BuyerId), form2.FormId, invoice), Err: (string?)null); }
            catch (RpcException ex) { return (Result: (IPaymentResult?)null, Err: ex.RpcError.Message); }
        });

        var outcomes = await Task.WhenAll(t1, t2);
        outcomes.Count(o => o.Err == null).ShouldBe(1);
        outcomes.Single(o => o.Err != null).Err.ShouldBe("MEDIA_ALREADY_PAID");

        // Verify balances: buyer debited ONCE, channel credited, bot NOT credited
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BuyerId)).ShouldBe(175);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(0);
        var (channelCurrent, channelOverall) = await ChannelRevenueHelper.GetBalanceAsync(
            mongo.Database, BroadcastChannelId, ChannelRevenueHelper.StarsCurrency);
        channelCurrent.ShouldBe(75);
        channelOverall.ShouldBe(75);

        // Verify TDLib-compliant transaction shape: shared TransactionId, Title == null, ExtendedMedia present, MsgId == 500
        var buyerTx = await mongo.Database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(x => x.UserId == BuyerId).SingleAsync();
        var channelTx = await mongo.Database.GetCollection<ChannelRevenueTransactionDocument>(ChannelRevenueHelper.TransactionCollection)
            .Find(x => x.PeerId == BroadcastChannelId).SingleAsync();

        buyerTx.TransactionId.ShouldBe(channelTx.TransactionId);
        buyerTx.Title.ShouldBeNull();
        channelTx.Title.ShouldBeNull();
        buyerTx.PeerChannelId.ShouldBe(BroadcastChannelId);
        channelTx.SourceUserId.ShouldBe(BuyerId);
        buyerTx.MsgId.ShouldBe(500);
        channelTx.MsgId.ShouldBe(500);
        buyerTx.ExtendedMedia.ShouldNotBeNull().Count.ShouldBe(1);
        channelTx.ExtendedMedia.ShouldNotBeNull().Count.ShouldBe(1);

        // No updateBotPurchasedPaidMedia for a broadcast channel post
        botSender.Verify(b => b.PushUpdateToBotAsync(It.IsAny<long>(), It.IsAny<Func<int, IUpdate>>(),
            It.IsAny<IList<IUser>?>(), It.IsAny<IList<IChat>?>()), Times.Never);

        // Other sessions push excludes PermAuthKeyId (999L)
        objectSender.Verify(o => o.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == BuyerId),
            It.IsAny<IObject>(),
            999L,
            It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(),
            It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()), Times.Once);

        // Submitting the used form again -> MEDIA_ALREADY_PAID (checked before consume)
        (await ErrorOf(() => service.PayAsync(RequestInput(BuyerId), form.FormId, invoice)))
            .ShouldBe("MEDIA_ALREADY_PAID");
    }

    [RequiresMongoDbFact]
    public async Task BotPrivateChatPaidMedia_CreditsBotWithAffiliate_PushesBotUpdate_AndRefundsCleanly()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var queries = CreateQueries();
        var botSender = new Mock<IBotUpdatesSender>(MockBehavior.Loose);
        TUpdateBotPurchasedPaidMedia? capturedBotUpdate = null;
        IList<IUser>? capturedBotUsers = null;
        botSender.Setup(b => b.PushUpdateToBotAsync(BotId, It.IsAny<Func<int, IUpdate>>(), It.IsAny<IList<IUser>?>(), It.IsAny<IList<IChat>?>()))
            .Callback((long _, Func<int, IUpdate> factory, IList<IUser>? users, IList<IChat>? _) =>
            {
                capturedBotUpdate = factory(42) as TUpdateBotPurchasedPaidMedia;
                capturedBotUsers = users;
            })
            .Returns(Task.CompletedTask);

        var service = CreateService(mongo.Database, queries: queries, botUpdatesSender: botSender);

        // Configure 10% (100 permille) affiliate referral for BuyerId -> BotId -> AffiliateUserId
        await mongo.Database.GetCollection<BsonDocument>("star_referrals").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "ref-1",
            ["user_id"] = BuyerId,
            ["bot_id"] = BotId,
            ["commission_permille"] = 100,
            ["peer_user_id"] = AffiliateUserId,
            ["revoked"] = false
        });

        var prepared = await service.PrepareForSendAsync(
            RequestInput(BotId),
            new TInputMediaPaidMedia { StarsAmount = 100, ExtendedMedia = [SampleInputPhoto()], Payload = "sku-99" },
            new Peer(PeerType.User, BuyerId),
            null,
            BotId,
            () => Task.FromResult(15));
        await service.SaveDocumentAsync(prepared.Document);

        // Buyer's inbox copy in eventflow-messagereadmodel has OwnerPeerId = BuyerId, MessageId = 88,
        // pointing back to Bot's outbox (SenderPeerId = BotId, SenderMessageId = 15).
        await mongo.Database.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"msg-{BuyerId}-88",
            ["OwnerPeerId"] = BuyerId,
            ["ToPeerId"] = BuyerId,
            ["MessageId"] = 88,
            ["SenderPeerId"] = BotId,
            ["SenderMessageId"] = 15,
            ["Media"] = new BsonBinaryData(prepared.PreviewMedia.ToBytes())
        });

        // Buyer gets extended media before paying -> empty
        var preUpdates = (await service.GetExtendedMediaAsync(RequestInput(BuyerId), new TInputPeerUser { UserId = BotId }, [88]))
            .ShouldBeOfType<TUpdates>();
        preUpdates.Updates.ShouldBeEmpty();

        // Buyer gets payment form referencing THEIR inbox message id (88) in chat with BotId
        var invoice = new TInputInvoiceMessage { Peer = new TInputPeerUser { UserId = BotId }, MsgId = 88 };
        var form = (await service.TryBuildPaymentFormAsync(RequestInput(BuyerId), invoice))
            .ShouldBeOfType<TPaymentFormStars>();
        form.BotId.ShouldBe(BotId);
        form.Users.ShouldContain(u => u.Id == BotId);

        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BuyerId, 150);
        var payResult = (await service.PayAsync(RequestInput(BuyerId), form.FormId, invoice))
            .ShouldBeOfType<TPaymentResult>();
        var returnedUpdate = payResult.Updates.ShouldBeOfType<TUpdates>().Updates.ShouldHaveSingleItem()
            .ShouldBeOfType<TUpdateMessageExtendedMedia>();
        returnedUpdate.MsgId.ShouldBe(88);
        returnedUpdate.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMedia>();

        // Verify balances: buyer -100, bot +90, affiliate +10
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BuyerId)).ShouldBe(50);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(90);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, AffiliateUserId)).ShouldBe(10);

        // Verify bot received updateBotPurchasedPaidMedia via IBotUpdatesSender with qts & buyer user
        capturedBotUpdate.ShouldNotBeNull();
        capturedBotUpdate!.UserId.ShouldBe(BuyerId);
        capturedBotUpdate.Payload.ShouldBe("sku-99");
        capturedBotUpdate.Qts.ShouldBe(42);
        capturedBotUsers.ShouldNotBeNull().ShouldContain(u => u.Id == BuyerId);

        // Verify TDLib transaction rows & shared TransactionId
        var buyerTx = await mongo.Database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(x => x.UserId == BuyerId && !x.Refund).SingleAsync();
        var botTx = await mongo.Database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(x => x.UserId == BotId && !x.Refund).SingleAsync();

        buyerTx.TransactionId.ShouldBe(botTx.TransactionId);
        buyerTx.Title.ShouldBeNull();
        botTx.Title.ShouldBeNull();
        buyerTx.PeerUserId.ShouldBe(BotId);
        botTx.PeerUserId.ShouldBe(BuyerId);
        buyerTx.BotPayload.ShouldBeNull();
        Encoding.UTF8.GetString(botTx.BotPayload!).ShouldBe("sku-99");
        botTx.StarrefCommissionPermille.ShouldBe(100);
        botTx.StarrefAmount.ShouldBe(10);
        buyerTx.ExtendedMedia.ShouldNotBeNull().Count.ShouldBe(1);
        botTx.ExtendedMedia.ShouldNotBeNull().Count.ShouldBe(1);

        // Verify getExtendedMedia after purchase returns revealed media
        var postUpdates = (await service.GetExtendedMediaAsync(RequestInput(BuyerId), new TInputPeerUser { UserId = BotId }, [88]))
            .ShouldBeOfType<TUpdates>();
        postUpdates.Updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateMessageExtendedMedia>().MsgId.ShouldBe(88);

        // Bot refunds the charge via payments.refundStarsCharge -> succeeds & preserves ExtendedMedia
        var refundHandler = new RefundStarsChargeHandler(
            mongo.Database,
            new PeerHelper(),
            queries.Object,
            Mock.Of<IMessageAppService>(),
            Mock.Of<IObjectMessageSender>(),
            NullLogger<RefundStarsChargeHandler>.Instance);

        await refundHandler.HandleAsync(RequestInput(BotId), new RequestRefundStarsCharge
        {
            UserId = new TInputUser { UserId = BuyerId },
            ChargeId = botTx.TransactionId
        });

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(0);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BuyerId)).ShouldBe(140); // 50 + 90 refunded
        var refundRows = await mongo.Database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(x => x.TransactionId == botTx.TransactionId && x.Refund).ToListAsync();
        refundRows.Count.ShouldBe(2);
        refundRows.All(r => r.ExtendedMedia?.Count == 1 && r.Title == null).ShouldBeTrue();
        refundRows.Single(r => r.UserId == BotId).BotPayload.ShouldNotBeNull();
        refundRows.Single(r => r.UserId == BuyerId).BotPayload.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task ForwardedChannelAndBotPaidMedia_ResolvePayAndUnlockBothCopies()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bc = MockChannel(BroadcastChannelId, broadcast: true, admins: (AdminId, true, true));
        var queries = CreateQueries(broadcastChannel: bc);
        var service = CreateService(mongo.Database, queries: queries);

        // Channel post at BroadcastChannelId / 300
        var prepared = await service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 25, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId),
            bc,
            BroadcastChannelId,
            () => Task.FromResult(300));
        await service.SaveDocumentAsync(prepared.Document);

        // Forwarded to BuyerId's private chat with StrangerId (Buyer's copy: OwnerPeerId = BuyerId, MsgId = 901)
        await mongo.Database.GetCollection<BsonDocument>("eventflow-messagereadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"msg-{BuyerId}-901",
            ["OwnerPeerId"] = BuyerId,
            ["ToPeerId"] = BuyerId,
            ["MessageId"] = 901,
            ["SenderPeerId"] = StrangerId,
            ["SenderMessageId"] = 701,
            ["Media"] = new BsonBinaryData(prepared.PreviewMedia.ToBytes()),
            ["FwdHeader"] = new BsonDocument
            {
                ["FromId"] = new BsonDocument { ["PeerType"] = (int)PeerType.Channel, ["PeerId"] = BroadcastChannelId },
                ["ChannelPost"] = 300
            }
        });

        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BuyerId, 100);
        var fwdInvoice = new TInputInvoiceMessage { Peer = new TInputPeerUser { UserId = StrangerId }, MsgId = 901 };
        var form = (await service.TryBuildPaymentFormAsync(RequestInput(BuyerId), fwdInvoice))
            .ShouldBeOfType<TPaymentFormStars>();
        var paymentResult = (await service.PayAsync(RequestInput(BuyerId), form.FormId, fwdInvoice))
            .ShouldBeOfType<TPaymentResult>();

        // Returns BOTH the forwarded copy update (901) AND the canonical channel post update (300)!
        var extUpdates = paymentResult.Updates.ShouldBeOfType<TUpdates>().Updates
            .OfType<TUpdateMessageExtendedMedia>().ToList();
        extUpdates.Count.ShouldBe(2);
        extUpdates.ShouldContain(u => u.MsgId == 901);
        extUpdates.Any(u => u.Peer is TPeerChannel ch && ch.ChannelId == BroadcastChannelId && u.MsgId == 300).ShouldBeTrue();

        // Also test forward-alias resolution for a forwarded bot paid media copy
        await PaidMediaHelper.SaveForwardAliasAsync(mongo.Database, StrangerId, 950, prepared.Document.Id);
        var resolvedAlias = await PaidMediaHelper.ResolveMessageAsync(
            mongo.Database, new Peer(PeerType.User, BuyerId), StrangerId, 950);
        resolvedAlias.ShouldNotBeNull();
        resolvedAlias!.Document.Id.ShouldBe(prepared.Document.Id);
    }

    [RequiresMongoDbFact]
    public async Task PaymentForm_AmountMismatch_Returns406_WhenScheduledPriceChanges()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bc = MockChannel(BroadcastChannelId, broadcast: true, admins: (AdminId, true, true));
        var service = CreateService(mongo.Database, queries: CreateQueries(broadcastChannel: bc));

        var prepared = await service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 30, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId),
            bc,
            BroadcastChannelId,
            () => Task.FromResult(610));
        await service.SaveDocumentAsync(prepared.Document);

        var invoice = new TInputInvoiceMessage
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            MsgId = 610
        };
        var form = (await service.TryBuildPaymentFormAsync(RequestInput(BuyerId), invoice))
            .ShouldBeOfType<TPaymentFormStars>();

        // Simulate price change before checkout
        await service.UpdateDocumentMediaAsync(prepared.Document.Id, 60, [SamplePhoto()]);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            service.PayAsync(RequestInput(BuyerId), form.FormId, invoice));
        ex.RpcError.ErrorCode.ShouldBe(406);
        ex.RpcError.Message.ShouldBe("STARS_FORM_AMOUNT_MISMATCH");
    }

    [Fact]
    public void MessageAppService_PaidMediaBannedRights_ChecksPhotosAndVideosSeparately()
    {
        var photoOnly = new TMessageMediaPaidMedia
        {
            StarsAmount = 10,
            ExtendedMedia = [PaidMediaHelper.ToPreview(SamplePhoto())]
        };
        var videoOnly = new TMessageMediaPaidMedia
        {
            StarsAmount = 10,
            ExtendedMedia = [PaidMediaHelper.ToPreview(SampleVideo())]
        };

        var noPhotos = ChatBannedRights.CreateDefaultBannedRights();
        noPhotos.SendPhotos = true;
        var noVideos = ChatBannedRights.CreateDefaultBannedRights();
        noVideos.SendVideos = true;

        MessageAppService.GetMediaBannedRightsError(photoOnly, noPhotos)?.Message.ShouldBe("CHAT_SEND_PHOTOS_FORBIDDEN");
        MessageAppService.GetMediaBannedRightsError(photoOnly, noVideos).ShouldBeNull();
        MessageAppService.GetMediaBannedRightsError(videoOnly, noVideos)?.Message.ShouldBe("CHAT_SEND_VIDEOS_FORBIDDEN");
        MessageAppService.GetMediaBannedRightsError(videoOnly, noPhotos).ShouldBeNull();
    }

    [Fact]
    public async Task GetMessageEditData_ResolvesChannelPeer_AndAllowsBroadcastPostWithoutTimeLimit()
    {
        var oldPost = new Mock<IMessageReadModel>(MockBehavior.Loose);
        oldPost.SetupGet(m => m.OwnerPeerId).Returns(BroadcastChannelId);
        oldPost.SetupGet(m => m.MessageId).Returns(42);
        oldPost.SetupGet(m => m.SenderUserId).Returns(CreatorId);
        oldPost.SetupGet(m => m.Date).Returns(1_000_000); // long past 48h EditTimeLimit
        oldPost.SetupGet(m => m.Media2).Returns(new TMessageMediaPaidMedia
        {
            StarsAmount = 10,
            ExtendedMedia = [PaidMediaHelper.ToPreview(SamplePhoto())]
        });

        var queries = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queries.Setup(q => q.ProcessAsync(
                It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastChannelId, 42).Value),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(oldPost.Object);

        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelApp.Setup(c => c.GetAsync(BroadcastChannelId))
            .ReturnsAsync(MockChannel(BroadcastChannelId, broadcast: true, admins: (AdminId, true, true)));

        var handler = new GetMessageEditDataHandler(
            queries.Object,
            new PeerHelper(),
            channelApp.Object,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { EditTimeLimit = 3600 }));

        // Admin with EditMessages can edit caption of old broadcast channel paid media post
        var adminRes = (await handler.HandleAsync(RequestInput(AdminId), new RequestGetMessageEditData
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            Id = 42
        }));
        var unwrappedAdmin = adminRes is TRpcResult r1 ? r1.Result : adminRes;
        unwrappedAdmin.ShouldBeOfType<TMessageEditData>().Caption.ShouldBeTrue();

        // Non-admin subscriber cannot edit caption
        var strangerRes = (await handler.HandleAsync(RequestInput(StrangerId), new RequestGetMessageEditData
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            Id = 42
        }));
        var unwrappedStranger = strangerRes is TRpcResult r2 ? r2.Result : strangerRes;
        unwrappedStranger.ShouldBeOfType<TMessageEditData>().Caption.ShouldBeFalse();
    }

    [Fact]
    public async Task MessagePushDataBuilder_UsesPaidMediaLocKeys_AndStarsArgs()
    {
        var users = new Mock<IUserAppService>(MockBehavior.Loose);
        var sender = new Mock<IUserReadModel>(MockBehavior.Loose);
        sender.SetupGet(u => u.FirstName).Returns("Alice");
        users.Setup(u => u.GetAsync(BotId)).ReturnsAsync(sender.Object);
        users.Setup(u => u.GetAsync(CreatorId)).ReturnsAsync(sender.Object);

        var builder = new MessagePushDataBuilder(users.Object);
        var paidMedia = new TMessageMediaPaidMedia
        {
            StarsAmount = 45,
            ExtendedMedia = [PaidMediaHelper.ToPreview(SamplePhoto())]
        };

        var pmItem = new MessageItem(
            new Peer(PeerType.User, BuyerId),
            new Peer(PeerType.User, BuyerId),
            new Peer(PeerType.User, BotId),
            BotId,
            10,
            string.Empty,
            1_700_000_000,
            1,
            false,
            SendMessageType.Media,
            MessageType.Photo,
            MessageSubType.Normal,
            Media: paidMedia);

        var pmPush = await builder.BuildForPersonalMessageAsync(pmItem);
        pmPush.ShouldNotBeNull();
        pmPush!.LocKey.ShouldBe(PushNotificationTypes.MessagePaidMedia);
        pmPush.LocArgs.ShouldBe(["Alice", "45"]);
        pmPush.Custom.Attachb64.ShouldBeNull();

        var channelItem = new MessageItem(
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.User, CreatorId),
            CreatorId,
            11,
            string.Empty,
            1_700_000_000,
            2,
            false,
            SendMessageType.Media,
            MessageType.Photo,
            MessageSubType.Normal,
            Media: paidMedia,
            Post: true);

        var channelPush = await builder.BuildForChannelMessageAsync(channelItem, "MyChannel");
        channelPush.ShouldNotBeNull();
        channelPush!.LocKey.ShouldBe(PushNotificationTypes.ChannelMessagePaidMedia);
        channelPush.LocArgs.ShouldBe(["MyChannel", "45"]);
    }

    [RequiresMongoDbFact]
    public async Task MessageConverterService_BatchAndLiveReveal_RespectsPrivileges_AndDoesNotMutate()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bc = MockChannel(BroadcastChannelId, broadcast: true, admins: (AdminId, true, true));
        var service = CreateService(mongo.Database, queries: CreateQueries(broadcastChannel: bc));

        // Seed channel admin record in eventflow-channelreadmodel so batched admin lookup sees CreatorId & AdminId
        await mongo.Database.GetCollection<BsonDocument>("eventflow-channelreadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"channel-{BroadcastChannelId}",
            ["ChannelId"] = BroadcastChannelId,
            ["CreatorId"] = CreatorId,
            ["Broadcast"] = true,
            ["AdminList"] = new BsonArray
            {
                new BsonDocument { ["UserId"] = AdminId }
            }
        });

        var prepared = await service.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 40, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId),
            bc,
            BroadcastChannelId,
            () => Task.FromResult(777));
        prepared.Document.BuyerUserIds.Add(BuyerId);
        await service.SaveDocumentAsync(prepared.Document);

        var msgConverter = new Mock<IMessageConverter>(MockBehavior.Loose);
        msgConverter.Setup(c => c.ToMessage(It.IsAny<IMessageReadModel>()))
            .Returns((IMessageReadModel rm) => new TMessage { Id = rm.MessageId, PeerId = new TPeerChannel { ChannelId = rm.ToPeerId } });
        msgConverter.Setup(c => c.ToMessage(It.IsAny<MessageItem>()))
            .Returns((MessageItem item) => new TMessage { Id = item.MessageId, PeerId = new TPeerChannel { ChannelId = item.ToPeer.PeerId } });

        var msgLayered = new Mock<ILayeredService<IMessageConverter>>(MockBehavior.Loose);
        msgLayered.Setup(l => l.GetConverter(It.IsAny<int>())).Returns(msgConverter.Object);

        var mediaResponse = new Mock<IMessageMediaResponseService>(MockBehavior.Loose);
        mediaResponse.Setup(r => r.ToLayeredData(It.IsAny<IMessageMedia?>(), It.IsAny<int>()))
            .Returns((IMessageMedia? m, int _) => m);

        var optionsMonitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>(MockBehavior.Loose);
        optionsMonitor.SetupGet(o => o.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var converter = new MessageConverterService(
            mediaResponse.Object,
            msgLayered.Object,
            Mock.Of<ILayeredService<IMessageServiceConverter>>(),
            Mock.Of<ILayeredService<IMessageFwdHeaderConverter>>(),
            Mock.Of<ILayeredService<IPollConverter>>(),
            Mock.Of<IDataEncryptionHelper>(),
            optionsMonitor.Object,
            mongo.Database,
            NullLogger<MessageConverterService>.Instance);

        var sharedPreview = prepared.PreviewMedia;
        var rm = new Mock<IMessageReadModel>(MockBehavior.Loose);
        rm.SetupGet(m => m.OwnerPeerId).Returns(BroadcastChannelId);
        rm.SetupGet(m => m.ToPeerType).Returns(PeerType.Channel);
        rm.SetupGet(m => m.ToPeerId).Returns(BroadcastChannelId);
        rm.SetupGet(m => m.SenderPeerId).Returns(CreatorId);
        rm.SetupGet(m => m.SenderUserId).Returns(CreatorId);
        rm.SetupGet(m => m.MessageId).Returns(777);
        rm.SetupGet(m => m.Post).Returns(true);
        rm.SetupGet(m => m.SendMessageType).Returns(SendMessageType.Media);
        rm.SetupGet(m => m.Media2).Returns(sharedPreview);

        // Batch read-model reveal for Creator, Admin, Buyer -> revealed; Stranger -> preview
        foreach (var viewerId in new[] { CreatorId, AdminId, BuyerId })
        {
            var list = converter.ToMessageList(viewerId, [rm.Object], null, null, null);
            var paid = list.ShouldHaveSingleItem().ShouldBeOfType<TMessage>().Media.ShouldBeOfType<TMessageMediaPaidMedia>();
            paid.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMedia>();
        }

        // Original sharedPreview must NOT have been mutated in-place
        sharedPreview.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMediaPreview>();

        var strangerList = converter.ToMessageList(StrangerId, [rm.Object], null, null, null);
        strangerList.ShouldHaveSingleItem().ShouldBeOfType<TMessage>().Media.ShouldBeOfType<TMessageMediaPaidMedia>()
            .ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMediaPreview>();

        // Live MessageItem reveal (used for RPC response on send, admin pushes, scheduled history)
        var liveItem = new MessageItem(
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.User, CreatorId),
            CreatorId,
            777,
            string.Empty,
            1_700_000_000,
            1,
            true,
            SendMessageType.Media,
            MessageType.Photo,
            MessageSubType.Normal,
            Media: sharedPreview,
            Post: true);

        converter.ToMessage(AdminId, liveItem).ShouldBeOfType<TMessage>().Media.ShouldBeOfType<TMessageMediaPaidMedia>()
            .ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMedia>();
        converter.ToMessage(StrangerId, liveItem).ShouldBeOfType<TMessage>().Media.ShouldBeOfType<TMessageMediaPaidMedia>()
            .ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMediaPreview>();
        sharedPreview.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMediaPreview>();
    }

    [RequiresMongoDbFact]
    public async Task EditMessageHandler_PublishedRejectsMediaChange_AndScheduledEditsPrice()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bc = MockChannel(BroadcastChannelId, broadcast: true, admins: (AdminId, true, true));
        var queries = CreateQueries(broadcastChannel: bc);
        var paidMediaService = CreateService(mongo.Database, queries: queries);

        var prepared = await paidMediaService.PrepareForSendAsync(
            RequestInput(CreatorId),
            new TInputMediaPaidMedia { StarsAmount = 20, ExtendedMedia = [SampleInputPhoto()] },
            new Peer(PeerType.Channel, BroadcastChannelId),
            bc,
            BroadcastChannelId,
            () => Task.FromResult(810));
        await paidMediaService.SaveDocumentAsync(prepared.Document);

        var publishedPaidMsg = new Mock<IMessageReadModel>(MockBehavior.Loose);
        publishedPaidMsg.SetupGet(m => m.OwnerPeerId).Returns(BroadcastChannelId);
        publishedPaidMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.Channel);
        publishedPaidMsg.SetupGet(m => m.ToPeerId).Returns(BroadcastChannelId);
        publishedPaidMsg.SetupGet(m => m.SenderUserId).Returns(CreatorId);
        publishedPaidMsg.SetupGet(m => m.MessageId).Returns(810);
        publishedPaidMsg.SetupGet(m => m.Media2).Returns(prepared.PreviewMedia);

        var publishedPlainMsg = new Mock<IMessageReadModel>(MockBehavior.Loose);
        publishedPlainMsg.SetupGet(m => m.OwnerPeerId).Returns(BroadcastChannelId);
        publishedPlainMsg.SetupGet(m => m.ToPeerType).Returns(PeerType.Channel);
        publishedPlainMsg.SetupGet(m => m.ToPeerId).Returns(BroadcastChannelId);
        publishedPlainMsg.SetupGet(m => m.SenderUserId).Returns(CreatorId);
        publishedPlainMsg.SetupGet(m => m.MessageId).Returns(811);
        publishedPlainMsg.SetupGet(m => m.Media2).Returns(SamplePhoto());

        queries.Setup(q => q.ProcessAsync(It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastChannelId, 810).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(publishedPaidMsg.Object);
        queries.Setup(q => q.ProcessAsync(It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastChannelId, 811).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(publishedPlainMsg.Object);
        queries.Setup(q => q.ProcessAsync(It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastChannelId, 812).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IMessageReadModel?)null);

        // Scheduled paid media post queued at ScheduledMessageId = 812 with PreallocatedMessageId = 810
        var scheduledItem = new MessageItem(
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.User, CreatorId),
            CreatorId,
            810,
            "cap",
            1_700_000_000,
            55,
            true,
            SendMessageType.Media,
            MessageType.Photo,
            MessageSubType.Normal,
            Media: prepared.PreviewMedia,
            Post: true);
        var scheduledDoc = new ScheduledMessageDocument
        {
            Id = $"scheduled-{BroadcastChannelId}-812",
            ScheduledMessageId = 812,
            PreallocatedMessageId = 810,
            OwnerPeerId = BroadcastChannelId,
            SenderUserId = CreatorId,
            PeerId = BroadcastChannelId,
            PeerType = PeerType.Channel.ToString(),
            ScheduleDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds() > int.MaxValue ? int.MaxValue : (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
            Item = scheduledItem
        };

        var scheduledStore = new Mock<IScheduledMessageStore>(MockBehavior.Loose);
        scheduledStore.Setup(s => s.CheckQueueAccessAsync(It.IsAny<Peer>(), CreatorId)).ReturnsAsync(true);
        scheduledStore.Setup(s => s.GetQueueAsync(It.IsAny<Peer>(), CreatorId, true, It.Is<IReadOnlyList<int>?>(ids => ids != null && ids.Contains(812))))
            .ReturnsAsync([scheduledDoc]);
        scheduledStore.Setup(s => s.ClaimForUpdateAsync(It.Is<IReadOnlyList<ScheduledMessageDocument>>(
                docs => docs.Count == 1 && docs[0].Id == scheduledDoc.Id)))
            .ReturnsAsync(new ScheduledMessageClaim([scheduledDoc], () => Task.CompletedTask));
        scheduledStore.Setup(s => s.BuildNewScheduledUpdates(It.IsAny<IReadOnlyList<ScheduledMessageDocument>>(), CreatorId, It.IsAny<int>()))
            .Returns(new TUpdates { Updates = [], Users = [], Chats = [], Date = 1 });
        scheduledStore.Setup(s => s.GetQueueAudienceAsync(It.IsAny<Peer>(), CreatorId))
            .ReturnsAsync([CreatorId, AdminId]);

        var urlAuth = new Mock<IUrlAuthService>(MockBehavior.Loose);
        urlAuth.Setup(u => u.NormalizeAsync(It.IsAny<long>(), It.IsAny<IReplyMarkup?>()))
            .ReturnsAsync((long _, IReplyMarkup? rm) => rm);

        var optionsMonitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>(MockBehavior.Loose);
        optionsMonitor.SetupGet(o => o.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var handler = new EditMessageHandler(
            Mock.Of<IMediaHelper>(),
            Mock.Of<ICommandBus>(),
            new PeerHelper(),
            Mock.Of<IMessageAppService>(),
            Mock.Of<IDataEncryptionHelper>(),
            Mock.Of<IChannelAdminRightsChecker>(),
            optionsMonitor.Object,
            queries.Object,
            mongo.Database,
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IMessageConverterService>(),
            scheduledStore.Object,
            Mock.Of<IScheduledMessageDispatcher>(),
            Mock.Of<IGeoProximityAlertService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IMessageEncryptionHelper>(),
            Mock.Of<IPremiumLimitGuard>(),
            urlAuth.Object,
            paidMediaService);

        // Published paid media cannot replace media/price -> MEDIA_PREV_INVALID
        (await ErrorOf(() => handler.HandleAsync(RequestInput(CreatorId), new RequestEditMessage
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            Id = 810,
            Media = new TInputMediaPaidMedia { StarsAmount = 50, ExtendedMedia = [SampleInputPhoto()] }
        }))).ShouldBe("MEDIA_PREV_INVALID");

        // Published non-paid media cannot be converted to paid media -> MEDIA_NEW_INVALID
        (await ErrorOf(() => handler.HandleAsync(RequestInput(CreatorId), new RequestEditMessage
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            Id = 811,
            Media = new TInputMediaPaidMedia { StarsAmount = 50, ExtendedMedia = [SampleInputPhoto()] }
        }))).ShouldBe("MEDIA_NEW_INVALID");

        // Scheduled paid media CAN edit its price (Android StarsController.updateMediaPrice)
        await handler.HandleAsync(RequestInput(CreatorId), new RequestEditMessage
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            Id = 812,
            Media = new TInputMediaPaidMedia { StarsAmount = 95, ExtendedMedia = [SampleInputPhoto()] }
        });

        var updatedDoc = await PaidMediaHelper.FindAsync(mongo.Database, BroadcastChannelId, 810);
        updatedDoc.ShouldNotBeNull();
        updatedDoc!.StarsAmount.ShouldBe(95);
        scheduledStore.Verify(s => s.ReplaceAsync(It.Is<ScheduledMessageDocument>(d =>
            d.Item.Media is TMessageMediaPaidMedia && ((TMessageMediaPaidMedia)d.Item.Media).StarsAmount == 95)), Times.Once);
    }

    [Fact]
    public async Task ForwardMessagesHandler_RejectsDropAuthor_OnPaidMedia()
    {
        var paidMsg = new Mock<IMessageReadModel>(MockBehavior.Loose);
        paidMsg.SetupGet(m => m.OwnerPeerId).Returns(BroadcastChannelId);
        paidMsg.SetupGet(m => m.MessageId).Returns(50);
        paidMsg.SetupGet(m => m.Media2).Returns(new TMessageMediaPaidMedia
        {
            StarsAmount = 10,
            ExtendedMedia = [PaidMediaHelper.ToPreview(SamplePhoto())]
        });

        var queries = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetMessagesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([paidMsg.Object]);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockChannel(BroadcastChannelId, broadcast: true));

        var handler = new ForwardMessagesHandler(
            Mock.Of<ICommandBus>(),
            new PeerHelper(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IMessageAppService>(),
            queries.Object,
            Mock.Of<IMongoDatabase>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IMessageEncryptionHelper>(),
            Mock.Of<IBlockCacheAppService>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IMessageEffectAppService>(),
            Mock.Of<ITopPeerUsageRecorder>(),
            Mock.Of<IBotBroadcastLimiter>(),
            Mock.Of<IPrivateChatNoForwardsService>(),
            Mock.Of<IBoostService>());

        (await ErrorOf(() => handler.HandleAsync(RequestInput(BuyerId), new RequestForwardMessages
        {
            FromPeer = new TInputPeerChannel { ChannelId = BroadcastChannelId, AccessHash = 0 },
            ToPeer = new TInputPeerSelf(),
            Id = [50],
            RandomId = [12345L],
            DropAuthor = true
        }))).ShouldBe("CHAT_FORWARDS_RESTRICTED");
    }

    [Fact]
    public void LayerConverters_ConvertInnerRevealedPaidMedia_WithoutMutatingInput()
    {
        var docAttrService = new Mock<IDocumentAttributeVideoResponseService>(MockBehavior.Loose);
        docAttrService.Setup(s => s.ToLayeredData(It.IsAny<TVector<IDocumentAttribute>>(), It.IsAny<int>()))
            .Returns((TVector<IDocumentAttribute> attrs, int _) => attrs);

        var mapper = new Mock<IObjectMapper>(MockBehavior.Loose);
        mapper.Setup(m => m.Map<TDocument, TDocument>(It.IsAny<TDocument>()))
            .Returns((TDocument d) => new TDocument
            {
                Id = d.Id,
                AccessHash = d.AccessHash,
                FileReference = d.FileReference,
                Date = d.Date,
                MimeType = d.MimeType,
                Size = d.Size,
                DcId = d.DcId,
                Attributes = d.Attributes
            });

        var latestDocConverter = new Mock<IMessageMediaDocumentResponseConverter>(MockBehavior.Loose);
        latestDocConverter.Setup(c => c.ToLayeredData(It.IsAny<TMessageMediaDocument>()))
            .Returns((TMessageMediaDocument d) => new TMessageMediaDocument { Video = d.Video, Document = d.Document });

        var oldLayerDoc = new Mock<IMessageMedia>(MockBehavior.Loose).Object;
        var oldDocConverter = new Mock<IMessageMediaDocumentResponseConverter>(MockBehavior.Loose);
        oldDocConverter.Setup(c => c.ToLayeredData(It.IsAny<TMessageMediaDocument>()))
            .Returns(oldLayerDoc);

        var docLayered = new Mock<ILayeredService<IMessageMediaDocumentResponseConverter>>(MockBehavior.Loose);
        docLayered.Setup(l => l.GetConverter(Layers.LayerLatest)).Returns(latestDocConverter.Object);
        docLayered.Setup(l => l.GetConverter(196)).Returns(oldDocConverter.Object);

        var mediaResponseService = new MessageMediaResponseService(
            docAttrService.Object,
            mapper.Object,
            docLayered.Object,
            Mock.Of<ILayeredService<IMessageMediaGiveawayResponseConverter>>(),
            Mock.Of<ILayeredService<IMessageMediaGiveawayResultsResponseConverter>>(),
            Mock.Of<ILayeredService<IInputMediaDocumentExternalResponseConverter>>(),
            Mock.Of<ILayeredService<IInputMediaDocumentResponseConverter>>(),
            Mock.Of<ILayeredService<IInputMediaInvoiceResponseConverter>>(),
            Mock.Of<ILayeredService<IInputMediaPaidMediaResponseConverter>>(),
            Mock.Of<ILayeredService<IInputMediaUploadedDocumentResponseConverter>>());

        var originalVideo = SampleVideo();
        var inputPaidMedia = new TMessageMediaPaidMedia
        {
            StarsAmount = 35,
            ExtendedMedia = [new TMessageExtendedMedia { Media = originalVideo }]
        };

        var converted = mediaResponseService.ToLayeredData(inputPaidMedia, 196).ShouldBeOfType<TMessageMediaPaidMedia>();
        converted.ShouldNotBeSameAs(inputPaidMedia);
        converted.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMedia>().Media.ShouldBeSameAs(oldLayerDoc);
        // Original was NOT mutated
        inputPaidMedia.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMedia>().Media.ShouldBeSameAs(originalVideo);

        // UpdatesResponseService converts inner revealed media inside TUpdateMessageExtendedMedia
        var extUpdateConverter = new Mock<IUpdateMessageExtendedMediaResponseConverter>(MockBehavior.Loose);
        extUpdateConverter.Setup(c => c.ToLayeredData(It.IsAny<TUpdateMessageExtendedMedia>()))
            .Returns((TUpdateMessageExtendedMedia u) => u);
        var extUpdateLayered = new Mock<ILayeredService<IUpdateMessageExtendedMediaResponseConverter>>(MockBehavior.Loose);
        extUpdateLayered.Setup(l => l.GetConverter(196)).Returns(extUpdateConverter.Object);

        var updatesResponseService = new UpdatesResponseService(
            Mock.Of<IMessageResponseService>(),
            Mock.Of<IUserResponseService>(),
            Mock.Of<IChannelResponseService>(),
            Mock.Of<IChannelParticipantResponseService>(),
            Mock.Of<IEmojiStatusResponseService>(),
            Mock.Of<IChatInviteExportedResponseService>(),
            Mock.Of<IDialogFilterResponseService>(),
            Mock.Of<IMessageReactionsResponseService>(),
            Mock.Of<IPhoneCallResponseService>(),
            mediaResponseService,
            docAttrService.Object,
            Mock.Of<ILayeredService<IUpdateDeleteScheduledMessagesResponseConverter>>(),
            Mock.Of<ILayeredService<IUpdateStarsBalanceResponseConverter>>(),
            Mock.Of<ILayeredService<IUpdateGroupCallResponseConverter>>(),
            Mock.Of<ILayeredService<IBoostResponseConverter>>(),
            Mock.Of<IAccessHashHelper2>(),
            extUpdateLayered.Object);

        var rawUpdate = new TUpdateMessageExtendedMedia
        {
            Peer = new TPeerChannel { ChannelId = BroadcastChannelId },
            MsgId = 500,
            ExtendedMedia = [new TMessageExtendedMedia { Media = originalVideo }]
        };
        var layeredUpdate = updatesResponseService.ToLayeredData(BuyerId, 1, rawUpdate, 196, null)
            .ShouldBeOfType<TUpdateMessageExtendedMedia>();
        layeredUpdate.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMedia>().Media.ShouldBeSameAs(oldLayerDoc);
        rawUpdate.ExtendedMedia.ShouldHaveSingleItem().ShouldBeOfType<TMessageExtendedMedia>().Media.ShouldBeSameAs(originalVideo);
    }

    [Fact]
    public async Task GetUpdatesByGlobalSeqNoQueryHandler_ReplaysBotQtsUpdatesByMinQts_RegardlessOfGlobalSeqNoSkew()
    {
        var botUpdate = new TUpdateBotPurchasedPaidMedia { UserId = BuyerId, Payload = "order-qts", Qts = 3 };
        var rm = new MyTelegram.ReadModel.MongoDB.UpdatesReadModel();
        var ev = new MyTelegram.Domain.Aggregates.Updates.UpdatesCreatedEvent(
            BotId, null, null, null, null, UpdatesType.BotQtsUpdates,
            pts: 0, messageId: 3, date: 1_700_000_000, globalSeqNo: 100,
            updates: [botUpdate], users: [BuyerId], chats: null, channelSend: null);
        await rm.ApplyAsync(
            Mock.Of<global::EventFlow.ReadStores.IReadModelContext>(),
            new global::EventFlow.Aggregates.DomainEvent<MyTelegram.Domain.Aggregates.Updates.UpdatesAggregate,
                MyTelegram.Domain.Aggregates.Updates.UpdatesId,
                MyTelegram.Domain.Aggregates.Updates.UpdatesCreatedEvent>(
                ev, new global::EventFlow.Aggregates.Metadata(), DateTimeOffset.UtcNow,
                MyTelegram.Domain.Aggregates.Updates.UpdatesId.New, 1),
            CancellationToken.None);

        var store = new Mock<MyTelegram.EventFlow.ReadStores.IQueryOnlyReadModelStore<MyTelegram.ReadModel.MongoDB.UpdatesReadModel>>(MockBehavior.Loose);
        store.Setup(s => s.FindAsync(
                It.IsAny<System.Linq.Expressions.Expression<Func<MyTelegram.ReadModel.MongoDB.UpdatesReadModel, bool>>>(),
                It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<MyTelegram.EventFlow.ReadStores.SortOptions<MyTelegram.ReadModel.MongoDB.UpdatesReadModel>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((System.Linq.Expressions.Expression<Func<MyTelegram.ReadModel.MongoDB.UpdatesReadModel, bool>> pred,
                    int _, int _, MyTelegram.EventFlow.ReadStores.SortOptions<MyTelegram.ReadModel.MongoDB.UpdatesReadModel>? _, CancellationToken _) =>
                new[] { rm }.Where(pred.Compile()).ToList());

        var handler = new MyTelegram.QueryHandlers.MongoDB.Updates.GetUpdatesByGlobalSeqNoQueryHandler(store.Object);

        // Even when MinGlobalSeqNo (50000) > row's GlobalSeqNo (100) due to CommandServer/QueryServer HiLo skew,
        // MinQts = 2 MUST return the qts=3 bot update!
        var found = await handler.ExecuteQueryAsync(
            new GetUpdatesByGlobalSeqNoQuery(BotId, 999L, MinGlobalSeqNo: 50_000, Limit: 100, MinQts: 2),
            CancellationToken.None);
        found.ShouldHaveSingleItem().Updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateBotPurchasedPaidMedia>()
            .Payload.ShouldBe("order-qts");

        // Once bot acknowledges qts=3, MinQts = 3 returns nothing (no duplicate replay).
        var afterAck = await handler.ExecuteQueryAsync(
            new GetUpdatesByGlobalSeqNoQuery(BotId, 999L, MinGlobalSeqNo: 0, Limit: 100, MinQts: 3),
            CancellationToken.None);
        afterAck.ShouldBeEmpty();
    }

    [Fact]
    public void AdminLogMessageWithViews_SerializesCleanlyWhenForwardsSet()
    {
        var msg = new TMessage
        {
            Id = 2,
            PeerId = new TPeerChannel { ChannelId = BroadcastChannelId },
            Message = "Updated paid photo caption",
            Date = 1_700_000_000,
            Post = true,
            Media = new TMessageMediaEmpty(),
            Entities = new TVector<IMessageEntity>(),
            Views = 5,
            Forwards = 0
        };
        var bytes = msg.ToBytes();
        bytes.Length.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void RequestCommand2_SourceId_DistinguishesDifferentCommandTypes_WithSameReqMsgId()
    {
        var reqInfo = RequestInfo.Empty with { ReqMsgId = 77777L, UserId = CreatorId };
        var memberId = MyTelegram.Domain.Aggregates.Channel.ChannelMemberId.Create(BroadcastChannelId, BotId);
        var createCmd = new MyTelegram.Domain.Aggregates.Channel.CreateChannelMemberCommand(
            memberId, reqInfo, BroadcastChannelId, BotId, CreatorId, 1_700_000_000, true, null, true, null);
        var editAdminCmd = new MyTelegram.Domain.Aggregates.Channel.EditChannelAdminCommand2(
            memberId, reqInfo, BroadcastChannelId, BotId, 14, "PosterBot");
        var createCmdRetry = new MyTelegram.Domain.Aggregates.Channel.CreateChannelMemberCommand(
            memberId, reqInfo, BroadcastChannelId, BotId, CreatorId, 1_700_000_000, true, null, true, null);

        createCmd.GetSourceId().Value.ShouldBe(createCmdRetry.GetSourceId().Value);
        createCmd.GetSourceId().Value.ShouldNotBe(editAdminCmd.GetSourceId().Value);
    }
}
