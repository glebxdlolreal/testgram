using EventFlow;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Caching.Redis;
using MyTelegram.Core;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Search;

/// <summary>
/// Covers the granular mapping from a TL message filter to internal message types
/// (<see cref="MessageFilterHelper"/>) and media-to-type classification (<see cref="MediaHelper.GeMessageType"/>).
/// See https://corefork.telegram.org/api/search#filtering-by-message-type
/// </summary>
public class MessageFilterHelperTests
{
    private static MediaHelper CreateMediaHelper()
    {
        var serverOpts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        serverOpts.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        return new MediaHelper(
            serverOpts.Object,
            Mock.Of<ICacheManager<UserCacheItem>>(),
            Mock.Of<IQueryProcessor>(),
            new PeerHelper(),
            Mock.Of<IObjectMapper>(),
            Mock.Of<ICommandBus>(),
            NullLogger<MediaHelper>.Instance,
            Mock.Of<IFileReferenceHelper>(),
            Mock.Of<IMongoDatabase>(),
            Mock.Of<IStoryAccessService>());
    }

    [Fact]
    public void ShouldNotFilterByTypeWithoutAFilter()
    {
        MessageFilterHelper.GetMessageTypes(null).ShouldBeEmpty();
        MessageFilterHelper.GetMessageTypes(new TInputMessagesFilterEmpty()).ShouldBeEmpty();
    }

    [Fact]
    public void ShouldMatchOnlyPhotosAndVideosForTheCombinedFilter()
    {
        var types = MessageFilterHelper.GetMessageTypes(new TInputMessagesFilterPhotoVideo());

        types.ShouldBe([MessageType.Photo, MessageType.Video]);
    }

    [Fact]
    public void ShouldMatchBothVoiceAndRoundVideoForRoundVoiceFilter()
    {
        var types = MessageFilterHelper.GetMessageTypes(new TInputMessagesFilterRoundVoice());

        types.ShouldContain(MessageType.Voice);
        types.ShouldContain(MessageType.Video);
        types.ShouldNotContain(MessageType.Document);
    }

    [Fact]
    public void ShouldNotPolluteGranularMediaFiltersWithGenericDocuments()
    {
        foreach (var filter in new IMessagesFilter[]
                 {
                     new TInputMessagesFilterVideo(),
                     new TInputMessagesFilterRoundVideo(),
                     new TInputMessagesFilterPhotoVideo(),
                     new TInputMessagesFilterVoice(),
                     new TInputMessagesFilterRoundVoice(),
                     new TInputMessagesFilterMusic(),
                     new TInputMessagesFilterGif()
                 })
        {
            MessageFilterHelper.GetMessageTypes(filter).ShouldNotContain(MessageType.Document,
                $"{filter.GetType().Name} should not match generic Document messages");
        }
    }

    [Theory]
    [InlineData(typeof(TInputMessagesFilterPhotos), MessageType.Photo)]
    [InlineData(typeof(TInputMessagesFilterVideo), MessageType.Video)]
    [InlineData(typeof(TInputMessagesFilterRoundVideo), MessageType.Video)]
    [InlineData(typeof(TInputMessagesFilterDocument), MessageType.Document)]
    [InlineData(typeof(TInputMessagesFilterGif), MessageType.Gif)]
    [InlineData(typeof(TInputMessagesFilterVoice), MessageType.Voice)]
    [InlineData(typeof(TInputMessagesFilterMusic), MessageType.Music)]
    [InlineData(typeof(TInputMessagesFilterUrl), MessageType.Url)]
    [InlineData(typeof(TInputMessagesFilterGeo), MessageType.Geo)]
    [InlineData(typeof(TInputMessagesFilterContacts), MessageType.Contacts)]
    [InlineData(typeof(TInputMessagesFilterPoll), MessageType.Poll)]
    [InlineData(typeof(TInputMessagesFilterPhoneCalls), MessageType.PhoneCall)]
    public void ShouldMapGranularFiltersExactly(Type filterType, MessageType expected)
    {
        var filter = (IMessagesFilter)Activator.CreateInstance(filterType)!;

        MessageFilterHelper.GetMessageTypes(filter).ShouldBe([expected]);
    }

    [Fact]
    public void ShouldExpressPinnedAsAFlagRatherThanAType()
    {
        var filter = new TInputMessagesFilterPinned();

        MessageFilterHelper.IsPinnedFilter(filter).ShouldBeTrue();
        MessageFilterHelper.GetMessageTypes(filter).ShouldBeEmpty();
    }

    [Fact]
    public void ShouldExpressMyMentionsAsAFlagRatherThanAType()
    {
        var filter = new TInputMessagesFilterMyMentions();

        MessageFilterHelper.IsMyMentionsFilter(filter).ShouldBeTrue();
        MessageFilterHelper.GetMessageTypes(filter).ShouldBeEmpty();
    }

    [Fact]
    public void ShouldRecognizeChatPhotosFilter()
    {
        var filter = new TInputMessagesFilterChatPhotos();
        MessageFilterHelper.IsChatPhotosFilter(filter).ShouldBeTrue();
        MessageFilterHelper.GetMessageTypes(filter).ShouldBeEmpty();
        MessageFilterHelper.GetMessageActionType(filter).ShouldBe(MessageActionType.ChatEditPhoto);
        MessageFilterHelper.IsChatPhotosFilter(new TInputMessagesFilterPhotos()).ShouldBeFalse();
        MessageFilterHelper.GetMessageActionType(new TInputMessagesFilterPhotos()).ShouldBeNull();
    }

    [Fact]
    public void ShouldRejectEmptyAndMyMentionsForPositionsAndCalendar()
    {
        MessageFilterHelper.IsSupportedByPositionsAndCalendar(null).ShouldBeFalse();
        MessageFilterHelper.IsSupportedByPositionsAndCalendar(new TInputMessagesFilterEmpty()).ShouldBeFalse();
        MessageFilterHelper.IsSupportedByPositionsAndCalendar(new TInputMessagesFilterMyMentions()).ShouldBeFalse();
        MessageFilterHelper.IsSupportedByPositionsAndCalendar(new TInputMessagesFilterPhotos()).ShouldBeTrue();
    }

    [Fact]
    public void ShouldRejectAnUnknownFilterWithAnRpcError()
    {
        Should.Throw<RpcException>(() => MessageFilterHelper.GetMessageTypes(new UnknownFilter()))
            .RpcError.Message.ShouldBe("INPUT_FILTER_INVALID");
    }

    [Fact]
    public void MediaHelper_GeMessageType_ClassifiesDocumentSubtypesGranularly()
    {
        var helper = CreateMediaHelper();

        // Standard video
        helper.GeMessageType(new TMessageMediaDocument
        {
            Video = true,
            Document = new TDocument
            {
                MimeType = "video/mp4",
                Attributes = [new TDocumentAttributeVideo { W = 1280, H = 720, Duration = 15 }]
            }
        }).ShouldBe(MessageType.Video);

        // Round video note
        helper.GeMessageType(new TMessageMediaDocument
        {
            Round = true,
            Document = new TDocument
            {
                MimeType = "video/mp4",
                Attributes = [new TDocumentAttributeVideo { W = 384, H = 384, Duration = 8, RoundMessage = true }]
            }
        }).ShouldBe(MessageType.Video);

        // Animated GIF (silent MP4 carrying BOTH animated and video attributes -> Gif takes precedence!)
        helper.GeMessageType(new TMessageMediaDocument
        {
            Document = new TDocument
            {
                MimeType = "video/mp4",
                Attributes =
                [
                    new TDocumentAttributeAnimated(),
                    new TDocumentAttributeVideo { W = 480, H = 270, Duration = 3, Nosound = true }
                ]
            }
        }).ShouldBe(MessageType.Gif);

        // Legacy image/gif MIME without attributes -> Gif
        helper.GeMessageType(new TMessageMediaDocument
        {
            Document = new TDocument
            {
                MimeType = "image/gif",
                Attributes = []
            }
        }).ShouldBe(MessageType.Gif);

        // Voice message
        helper.GeMessageType(new TMessageMediaDocument
        {
            Voice = true,
            Document = new TDocument
            {
                MimeType = "audio/ogg",
                Attributes = [new TDocumentAttributeAudio { Voice = true, Duration = 5 }]
            }
        }).ShouldBe(MessageType.Voice);

        // Music track
        helper.GeMessageType(new TMessageMediaDocument
        {
            Document = new TDocument
            {
                MimeType = "audio/mpeg",
                Attributes = [new TDocumentAttributeAudio { Voice = false, Duration = 210, Title = "Song", Performer = "Artist" }]
            }
        }).ShouldBe(MessageType.Music);

        // Video sticker must NOT be classified as Video or Gif
        helper.GeMessageType(new TMessageMediaDocument
        {
            Document = new TDocument
            {
                MimeType = "video/webm",
                Attributes =
                [
                    new TDocumentAttributeSticker { Alt = "😀", Stickerset = new TInputStickerSetEmpty() },
                    new TDocumentAttributeVideo { W = 512, H = 512, Duration = 2 }
                ]
            }
        }).ShouldBe(MessageType.Document);

        // Plain file document
        helper.GeMessageType(new TMessageMediaDocument
        {
            Document = new TDocument
            {
                MimeType = "application/pdf",
                Attributes = [new TDocumentAttributeFilename { FileName = "spec.pdf" }]
            }
        }).ShouldBe(MessageType.Document);

        // Flag-only document media (e.g., expired TTL without Document payload)
        helper.GeMessageType(new TMessageMediaDocument { Voice = true }).ShouldBe(MessageType.Voice);
        helper.GeMessageType(new TMessageMediaDocument { Round = true }).ShouldBe(MessageType.Video);
        helper.GeMessageType(new TMessageMediaDocument { Video = true }).ShouldBe(MessageType.Video);
    }

    [Fact]
    public void MediaHelper_GeMessageType_ClassifiesAllOtherMediaTypes()
    {
        var helper = CreateMediaHelper();

        helper.GeMessageType(null).ShouldBe(MessageType.Text);
        helper.GeMessageType(new TMessageMediaEmpty()).ShouldBe(MessageType.Text);
        helper.GeMessageType(new TMessageMediaPhoto()).ShouldBe(MessageType.Photo);
        helper.GeMessageType(new TMessageMediaWebPage { Webpage = new TWebPageEmpty() }).ShouldBe(MessageType.Url);
        helper.GeMessageType(new TMessageMediaContact()).ShouldBe(MessageType.Contacts);
        helper.GeMessageType(new TMessageMediaGeo()).ShouldBe(MessageType.Geo);
        helper.GeMessageType(new TMessageMediaGeoLive()).ShouldBe(MessageType.Geo);
        helper.GeMessageType(new TMessageMediaVenue()).ShouldBe(MessageType.Geo);
        helper.GeMessageType(new TMessageMediaPoll()).ShouldBe(MessageType.Poll);
        helper.GeMessageType(new TMessageMediaDice()).ShouldBe(MessageType.Game);
        helper.GeMessageType(new TMessageMediaGame()).ShouldBe(MessageType.Game);
        helper.GeMessageType(new TMessageMediaInvoice()).ShouldBe(MessageType.Invoice);
        helper.GeMessageType(new TMessageMediaToDo()).ShouldBe(MessageType.Todo);
        helper.GeMessageType(new TMessageMediaVideoStream()).ShouldBe(MessageType.Video);
        helper.GeMessageType(new TMessageMediaGiveaway()).ShouldBe(MessageType.Text);
        helper.GeMessageType(new TMessageMediaGiveawayResults()).ShouldBe(MessageType.Text);

        // Paid media: video-only -> Video; photo -> Photo
        helper.GeMessageType(new TMessageMediaPaidMedia
        {
            StarsAmount = 10,
            ExtendedMedia = [new TMessageExtendedMediaPreview { VideoDuration = 12 }]
        }).ShouldBe(MessageType.Video);

        helper.GeMessageType(new TMessageMediaPaidMedia
        {
            StarsAmount = 10,
            ExtendedMedia = [new TMessageExtendedMediaPreview { W = 800, H = 600 }]
        }).ShouldBe(MessageType.Photo);
    }

    private sealed class UnknownFilter : IMessagesFilter
    {
        public uint ConstructorId => 0xdeadbeef;

        public void ComputeFlag()
        {
        }

        public void Serialize(System.Buffers.IBufferWriter<byte> writer)
        {
        }

        public void Deserialize(ref ReadOnlyMemory<byte> buffer)
        {
        }
    }
}
