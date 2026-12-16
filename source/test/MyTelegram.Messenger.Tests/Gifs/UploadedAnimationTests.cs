using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Services.Gifs;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Gifs;

public class UploadedAnimationTests
{
    [Fact]
    public void Only_thumbnail_less_mp4_animations_need_the_workaround()
    {
        var upload = new TInputMediaUploadedDocument
        {
            File = new TInputFile { Id = 7, Parts = 1, Name = "demo.mp4", Md5Checksum = "" },
            MimeType = "video/mp4",
            Attributes = [new TDocumentAttributeVideo()]
        };
        GifDocumentHelper.NeedsServerPreview(upload).ShouldBeFalse();
        upload.Attributes.Add(new TDocumentAttributeAnimated());
        GifDocumentHelper.NeedsServerPreview(upload).ShouldBeTrue();
        upload.Thumb = upload.File;
        GifDocumentHelper.NeedsServerPreview(upload).ShouldBeFalse();
        upload.Thumb = null;
        upload.ForceFile = true;
        GifDocumentHelper.NeedsServerPreview(upload).ShouldBeFalse();
        upload.ForceFile = false;
        upload.MimeType = "image/gif";
        GifDocumentHelper.NeedsServerPreview(upload).ShouldBeFalse();
        upload.MimeType = "video/mp4";
        upload.Attributes = [new TDocumentAttributeAnimated(), new TDocumentAttributeVideo { RoundMessage = true }];
        GifDocumentHelper.NeedsServerPreview(upload).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task Publishing_checks_the_source_and_preserves_silent_mp4_bytes(bool mp4, bool audio, bool valid)
    {
        var bytes = mp4 ? "0000ftypisom"u8.ToArray() : "not an MP4!!"u8.ToArray();
        var source = new TDocument
        {
            Id = 19, Size = bytes.Length, MimeType = "video/mp4", FileReference = ReadOnlyMemory<byte>.Empty,
            Attributes = [new TDocumentAttributeFilename { FileName = "preview.mp4" }]
        };
        var storage = new Mock<IStoredFileStorage>();
        var transcoder = new Mock<IVideoTranscoder>();
        var publisher = new Mock<IGifDocumentPublisher>();
        var conversions = new Mock<IGifMp4ConversionStore>();
        var info = new VideoInfo(640, 360, 1, "h264", HasAudio: audio);
        string? temp = null;
        storage.Setup(x => x.DownloadToFileAsync(19, It.IsAny<string>(), default))
            .Returns((long _, string path, CancellationToken _) =>
            {
                File.WriteAllBytes(temp = path, bytes);
                return Task.FromResult(true);
            });
        transcoder.Setup(x => x.ProbeAsync(It.IsAny<string>(), default)).ReturnsAsync(info);
        var result = new TDocument { Id = 33, MimeType = "video/mp4", FileReference = ReadOnlyMemory<byte>.Empty, Attributes = [] };
        publisher.Setup(x => x.PublishAsync(42, It.Is<string>(path => Enumerable.SequenceEqual(File.ReadAllBytes(path), bytes)),
            "preview.mp4", info, default, true)).ReturnsAsync(result);
        var service = new GifTranscodeService(storage.Object, transcoder.Object,
            Mock.Of<IFfmpegLocator>(x => x.IsAvailable), publisher.Object, conversions.Object,
            Mock.Of<IGifDocumentReader>(), NullLogger<GifTranscodeService>.Instance);

        var actual = await service.PublishUploadedMp4Async(42, source);
        actual.ShouldBe(valid ? result : null);
        temp.ShouldNotBeNull();
        File.Exists(temp).ShouldBeFalse();
        transcoder.Verify(x => x.ConvertGifToMp4Async(It.IsAny<string>(), It.IsAny<string>(), default), Times.Never);
        conversions.Verify(x => x.SetAsync(19, 33, default), valid ? Times.Once() : Times.Never());
        if (!valid) publisher.Verify(x => x.PublishAsync(42, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<VideoInfo>(), default, true), Times.Never);
    }

    [Fact]
    public async Task Failed_preview_removes_the_new_body_before_registering_a_document()
    {
        var storage = new Mock<IStoredFileStorage>();
        var mongo = new Mock<IMongoDatabase>(MockBehavior.Strict);
        var publisher = new GifDocumentPublisher(mongo.Object, storage.Object, Mock.Of<IGifDocumentReader>(),
            Mock.Of<IVideoTranscoder>(), NullLogger<GifDocumentPublisher>.Instance);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [1, 2]);
            (await publisher.PublishAsync(42, path, "demo.mp4", null, requireThumbnail: true)).ShouldBeNull();
            storage.Verify(x => x.DeleteObjectAsync(It.IsAny<long>(), null, default), Times.Once);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
