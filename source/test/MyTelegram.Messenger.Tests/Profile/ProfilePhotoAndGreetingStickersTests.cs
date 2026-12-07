using System.Reflection;
using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Handlers.LatestLayer.Photos;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Photos;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.Profile;

public class ProfilePhotoAndGreetingStickersTests
{
    private const long SelfId = 2001;
    private const long OtherId = 2002;
    private const long BotId = 500001;

    [Fact]
    public async Task UploadProfilePhoto_rejects_bot_fallback_and_missing_file()
    {
        var handler = new UploadProfilePhotoHandler(
            Mock.Of<IMediaHelper>(),
            Mock.Of<ICommandBus>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IMongoDatabase>());

        var exFallback = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUploadProfilePhoto
            {
                Bot = new TInputUser { UserId = BotId, AccessHash = 1 },
                Fallback = true
            }));
        exFallback.RpcError.Message.ShouldBe("BOT_FALLBACK_UNSUPPORTED");

        var exMissing = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUploadProfilePhoto()));
        exMissing.RpcError.Message.ShouldBe("PHOTO_FILE_MISSING");
    }

    [Fact]
    public async Task UpdateProfilePhoto_rejects_bot_fallback_and_clears_on_empty_photo()
    {
        UpdateProfilePhotoCommand? published = null;
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UpdateProfilePhotoCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<UserAggregate, UserId, IExecutionResult>, CancellationToken>((cmd, _) => published = (UpdateProfilePhotoCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        var handler = new UpdateProfilePhotoHandler(
            commandBus.Object,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IMongoDatabase>());

        var exFallback = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUpdateProfilePhoto
            {
                Bot = new TInputUser { UserId = BotId, AccessHash = 1 },
                Fallback = true,
                Id = new TInputPhotoEmpty()
            }));
        exFallback.RpcError.Message.ShouldBe("BOT_FALLBACK_UNSUPPORTED");

        await InvokeAsync(handler, SelfId, new RequestUpdateProfilePhoto
        {
            Fallback = true,
            Id = new TInputPhotoEmpty()
        });

        published.ShouldNotBeNull();
        published!.PhotoId.ShouldBeNull();
        published.Fallback.ShouldBeTrue();
    }

    [Fact]
    public async Task UploadContactProfilePhoto_validates_action_and_contact_existence()
    {
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputUser>(), SelfId))
            .Returns(new Peer(PeerType.User, OtherId));

        var targetUser = new Mock<IUserReadModel>();
        targetUser.SetupGet(u => u.UserId).Returns(OtherId);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(OtherId)).ReturnsAsync(targetUser.Object);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IContactReadModel?)null);

        var handler = new UploadContactProfilePhotoHandler(
            Mock.Of<ICommandBus>(),
            Mock.Of<IMediaHelper>(),
            peerHelper.Object,
            qp.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            userAppService.Object);

        var exNoAction = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUploadContactProfilePhoto
            {
                UserId = new TInputUser { UserId = OtherId, AccessHash = 1 },
                Suggest = false,
                Save = false
            }));
        exNoAction.RpcError.Message.ShouldBe("NEED_ACTION_MISSING");

        var exNotContact = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUploadContactProfilePhoto
            {
                UserId = new TInputUser { UserId = OtherId, AccessHash = 1 },
                Save = true
            }));
        exNotContact.RpcError.Message.ShouldBe("CONTACT_MISSING");
    }

    [Fact]
    public async Task GetUserPhotos_paginates_newest_first_with_main_photo_first_and_validates_max_id()
    {
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputUser>(), SelfId))
            .Returns(new Peer(PeerType.User, SelfId));

        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(u => u.UserId).Returns(SelfId);
        userRm.SetupGet(u => u.ProfilePhotoId).Returns(200L);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(userRm.Object);

        static IPhotoReadModel Photo(long id, int date)
        {
            var m = new Mock<IPhotoReadModel>();
            m.SetupGet(p => p.PhotoId).Returns(id);
            m.SetupGet(p => p.Date).Returns(date);
            return m.Object;
        }

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUserProfilePhotosQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IPhotoReadModel>)[Photo(100, 1000), Photo(200, 1500), Photo(300, 2000)]);

        var photoConverter = new Mock<IPhotoConverter>();
        photoConverter.Setup(c => c.ToPhoto(It.IsAny<IPhotoReadModel>()))
            .Returns((IPhotoReadModel rm) => new MyTelegram.Schema.TPhoto { Id = rm.PhotoId, Date = rm.Date, FileReference = [], Sizes = [], DcId = 2 });
        var layeredPhoto = new Mock<ILayeredService<IPhotoConverter>>();
        layeredPhoto.Setup(l => l.GetConverter(It.IsAny<int>())).Returns(photoConverter.Object);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.GetUserAsync(It.IsAny<IRequestWithAccessHashKeyId>(), SelfId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()))
            .ReturnsAsync(new TUser { Id = SelfId });

        var handler = new GetUserPhotosHandler(
            qp.Object,
            userAppService.Object,
            userConverter.Object,
            Mock.Of<IPhotoAppService>(),
            layeredPhoto.Object,
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            peerHelper.Object,
            Mock.Of<IBlockCacheAppService>());

        // Negative max_id rejected
        var badMaxEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestGetUserPhotos
            {
                UserId = new TInputUserSelf(),
                MaxId = -5,
                Limit = 10
            }));
        badMaxEx.RpcError.Message.ShouldBe("MAX_ID_INVALID");

        // Main photo (200) comes first, then newest remaining (300), then (100). Limit 2 -> TPhotosSlice(Count=3)
        var slice = (TPhotosSlice)(await InvokeAsync(handler, SelfId, new RequestGetUserPhotos
        {
            UserId = new TInputUserSelf(),
            Offset = 0,
            MaxId = 0,
            Limit = 2
        }))!;
        slice.Count.ShouldBe(3);
        slice.Photos.Select(p => p.Id).ShouldBe(new[] { 200L, 300L });
        slice.Users.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("👋⭐️")]
    [InlineData("👋⭐")]
    public async Task GetStickers_maps_greeting_emoticon_to_wave_stickers(string emoticon)
    {
        var search = new Mock<IStickerSearchService>();
        search.Setup(s => s.FindByEmoticonAsync("👋", false))
            .ReturnsAsync([9001L]);

        var doc = new TDocument
        {
            Id = 9001,
            AccessHash = 123,
            FileReference = ReadOnlyMemory<byte>.Empty,
            MimeType = "application/x-tgsticker",
            Attributes = [],
            Thumbs = [],
            VideoThumbs = [],
            DcId = 2
        };
        var mapper = new Mock<IStickerSetMapper>();
        mapper.Setup(m => m.BuildDocumentsAsync(It.IsAny<IRequestInput>(), It.IsAny<IReadOnlyList<long>>()))
            .ReturnsAsync(new List<IDocument> { doc });

        var handler = new GetStickersHandler(search.Object, mapper.Object);

        var result = (TStickers)(await InvokeAsync(handler, SelfId, new RequestGetStickers
        {
            Emoticon = emoticon,
            Hash = 0
        }))!;

        result.Stickers.Count.ShouldBe(1);
        result.Stickers[0].Id.ShouldBe(9001);
        search.Verify(s => s.FindByEmoticonAsync("👋", false), Times.Once);
    }

    [Fact]
    public async Task DeletePhotos_validates_session_access_hash_and_promotes_next_photo()
    {
        static IPhotoReadModel MakePhoto(long id, int date)
        {
            var m = new Mock<IPhotoReadModel>();
            m.SetupGet(p => p.PhotoId).Returns(id);
            m.SetupGet(p => p.Date).Returns(date);
            m.SetupGet(p => p.AccessHash).Returns(999999L); // DB hash differs from session hash
            return m.Object;
        }

        var p1 = MakePhoto(101, 1000);
        var p2 = MakePhoto(202, 2000);

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetPhotoListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IPhotoReadModel>)[p2]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUserProfilePhotosQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IPhotoReadModel>)[p1, p2]);

        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(u => u.UserId).Returns(SelfId);
        userRm.SetupGet(u => u.ProfilePhotoId).Returns(202L);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(userRm.Object);

        var accessHashHelper = new Mock<IAccessHashHelper2>();
        accessHashHelper.Setup(a => a.IsAccessHashValidAsync(It.IsAny<IRequestWithAccessHashKeyId>(), 202L, 55555L, AccessHashType.Photo))
            .Returns(new ValueTask<bool>(true));

        UpdateProfilePhotoCommand? promotedCmd = null;
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UpdateProfilePhotoCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<UserAggregate, UserId, IExecutionResult>, CancellationToken>((cmd, _) => promotedCmd = (UpdateProfilePhotoCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        var handler = new DeletePhotosHandler(qp.Object, commandBus.Object, userAppService.Object, accessHashHelper.Object);
        var deleted = (TVector<long>)(await InvokeAsync(handler, SelfId, new RequestDeletePhotos
        {
            Id = new TVector<IInputPhoto>(new TInputPhoto { Id = 202L, AccessHash = 55555L, FileReference = ReadOnlyMemory<byte>.Empty })
        }))!;

        deleted.ShouldBe(new[] { 202L });
        promotedCmd.ShouldNotBeNull();
        promotedCmd!.PhotoId.ShouldBe(101L);
        promotedCmd.Fallback.ShouldBeFalse();
    }

    [Fact]
    public void RequestCommand2_generates_distinct_SourceIds_for_detached_commands_with_ReqMsgId_zero()
    {
        var uid = UserId.Create(SelfId);
        var cmd1 = new UpdateProfilePhotoCommand(uid, RequestInfo.Empty with { ReqMsgId = 0, RequestId = Guid.NewGuid() }, 101, false);
        var cmd2 = new UpdateProfilePhotoCommand(uid, RequestInfo.Empty with { ReqMsgId = 0, RequestId = Guid.NewGuid() }, 102, false);
        cmd1.GetSourceId().Value.ShouldNotBe(cmd2.GetSourceId().Value);

        // Non-zero ReqMsgId stays deterministic for client retry deduplication
        var rpc1 = new UpdateProfilePhotoCommand(uid, RequestInfo.Empty with { ReqMsgId = 123456789 }, 101, false);
        var rpc2 = new UpdateProfilePhotoCommand(uid, RequestInfo.Empty with { ReqMsgId = 123456789 }, 101, false);
        rpc1.GetSourceId().Value.ShouldBe(rpc2.GetSourceId().Value);
    }

    private static async Task<object?> InvokeAsync(object handler, long userId, object request)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(handler, [input.Object, request])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
}
