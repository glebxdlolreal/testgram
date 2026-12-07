using System.Reflection;
using System.Security.Cryptography;
using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Contact;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Photos;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Photos;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Photos;
using MyTelegram.Services.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using IPhoto = MyTelegram.Schema.IPhoto;
using TPhoto = MyTelegram.Schema.TPhoto;

namespace MyTelegram.Messenger.Tests.Profile;

public class VideoAvatarTests
{
    private const long UserId = 2001;
    private const long OtherUserId = 2002;
    private const long ChannelId = 1000123;

    [Fact]
    public async Task Static_photo_delegates_directly_to_media_helper()
    {
        var mediaHelper = new Mock<IMediaHelper>();
        var storage = new Mock<IStoredFileStorage>(MockBehavior.Strict);
        var transcoder = new Mock<IVideoTranscoder>(MockBehavior.Strict);
        var expectedPhoto = new TPhoto { Id = 111, Sizes = [] };

        mediaHelper.Setup(m => m.SavePhotoAsync(
                10, UserId, 9001, false, null, 2, "avatar.jpg", "abc", null, true, UserId))
            .ReturnsAsync(new SavePhotoResult(111, expectedPhoto));

        var sut = CreateService(mediaHelper.Object, storage.Object, transcoder.Object, ffmpegAvailable: true);
        var result = await sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            10,
            UserId,
            UserId,
            new TInputFile { Id = 9001, Parts = 2, Name = "avatar.jpg", Md5Checksum = "abc" },
            Video: null,
            VideoStartTs: null,
            VideoEmojiMarkup: null,
            IsProfilePhoto: true));

        result.PhotoId.ShouldBe(111);
        result.Photo.ShouldBe(expectedPhoto);
        mediaHelper.VerifyAll();
    }

    [Fact]
    public async Task Dual_file_and_video_normalizes_video_uploads_u_variant_supplements_thumbs_and_cleans_temp_doc()
    {
        var mediaHelper = new Mock<IMediaHelper>();
        var storage = new Mock<IStoredFileStorage>();
        var transcoder = new Mock<IVideoTranscoder>();

        const long tempVideoDocId = 777001;
        const long finalPhotoId = 888002;
        var uploadedObjects = new List<(long FileId, string? Suffix, byte[] Bytes)>();

        mediaHelper.Setup(m => m.SaveMediaAsync(It.IsAny<TInputMediaUploadedDocument>(), UserId))
            .ReturnsAsync(new TMessageMediaDocument
            {
                Document = new TDocument
                {
                    Id = tempVideoDocId,
                    AccessHash = 123,
                    FileReference = new byte[] { 1, 2, 3 },
                    Date = 1700000000,
                    DcId = 2,
                    MimeType = "video/mp4",
                    Size = 4096,
                    Attributes = []
                }
            });

        // Download raw video for tempVideoDocId
        storage.Setup(s => s.DownloadToFileAsync(tempVideoDocId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<long, string, CancellationToken>((_, dest, _) => File.WriteAllBytes(dest, CreateFakeMp4Bytes(4096)))
            .ReturnsAsync(true);

        // Cover photo returned by file-server (missing stripped thumb `i` and size `b` to verify supplementation)
        var coverPhoto = new TPhoto
        {
            Id = finalPhotoId,
            AccessHash = 999,
            FileReference = new byte[] { 4, 5, 6 },
            Date = 1700000001,
            DcId = 2,
            Sizes =
            [
                new TPhotoSize { Type = "a", W = 160, H = 160, Size = 1000 },
                new TPhotoSize { Type = "c", W = 640, H = 640, Size = 8000 }
            ]
        };
        mediaHelper.Setup(m => m.SavePhotoToFileServerAsync(
                20, UserId, 5001, false, null, 1, "cover.jpg", "md5", null, true))
            .ReturnsAsync(new SavePhotoResult(finalPhotoId, coverPhoto, 8000));

        // Download cover `c` so ProfileAvatarImageHelper can generate missing `b` and stripped `i`
        storage.Setup(s => s.DownloadToFileAsync(finalPhotoId, It.IsAny<string>(), "c", It.IsAny<CancellationToken>()))
            .Callback<long, string, string?, CancellationToken>((_, dest, _, _) => WriteTestJpeg(dest, 640, 640, new Rgb24(220, 40, 40)))
            .ReturnsAsync(true);

        storage.Setup(s => s.UploadEncryptedFileAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Callback<long, string, CancellationToken, string?>((id, path, _, suffix) =>
                uploadedObjects.Add((id, suffix, File.ReadAllBytes(path))))
            .Returns(Task.CompletedTask);

        storage.Setup(s => s.DeleteObjectAsync(tempVideoDocId, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Probe returns compliant h264 yuv420p 640x640 4.0s -> remuxOnly = true
        transcoder.Setup(t => t.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoInfo(640, 640, 4, "h264", 4.0, HasAudio: true, PixelFormat: "yuv420p"));

        transcoder.Setup(t => t.NormalizeProfileVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), 800, true, It.IsAny<CancellationToken>()))
            .Callback<string, string, int, bool, CancellationToken>((_, dest, _, _, _) =>
                File.WriteAllBytes(dest, CreateFakeMp4Bytes(2048)))
            .ReturnsAsync(true);

        TPhoto? createdPhoto = null;
        bool createdHasVideo = false;
        int createdSize = 0;
        bool createdIsProfile = false;
        mediaHelper.Setup(m => m.CreatePhotoAsync(UserId, It.IsAny<IPhoto>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<bool>()))
            .Callback<long, IPhoto, bool, int, bool>((_, p, hv, sz, ip) =>
            {
                createdPhoto = (TPhoto)p;
                createdHasVideo = hv;
                createdSize = sz;
                createdIsProfile = ip;
            })
            .Returns(Task.CompletedTask);

        var sut = CreateService(mediaHelper.Object, storage.Object, transcoder.Object, ffmpegAvailable: true);
        var res = await sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            20,
            UserId,
            UserId,
            new TInputFile { Id = 5001, Parts = 1, Name = "cover.jpg", Md5Checksum = "md5" },
            new TInputFile { Id = 5002, Parts = 2, Name = "loop.mp4", Md5Checksum = "" },
            VideoStartTs: 1.5,
            VideoEmojiMarkup: null,
            IsProfilePhoto: true));

        res.PhotoId.ShouldBe(finalPhotoId);
        createdPhoto.ShouldNotBeNull();
        createdHasVideo.ShouldBeTrue();
        createdSize.ShouldBe(2048);
        createdIsProfile.ShouldBeTrue();

        // Video size `u` set with normalized metadata & video_start_ts
        createdPhoto!.VideoSizes.ShouldNotBeNull();
        createdPhoto.VideoSizes!.Count.ShouldBe(1);
        var vs = createdPhoto.VideoSizes[0].ShouldBeOfType<TVideoSize>();
        vs.Type.ShouldBe("u");
        vs.W.ShouldBe(640);
        vs.H.ShouldBe(640);
        vs.Size.ShouldBe(2048);
        vs.VideoStartTs.ShouldBe(1.5);

        // Cover sizes supplemented with `i` (stripped) and `b` (320x320) without re-uploading `a` or `c`
        createdPhoto.Sizes.OfType<TPhotoStrippedSize>().ShouldContain(s => s.Type == "i" && s.Bytes.Length > 3);
        createdPhoto.Sizes.OfType<TPhotoSize>().Select(s => s.Type).ShouldContain("a");
        createdPhoto.Sizes.OfType<TPhotoSize>().Select(s => s.Type).ShouldContain("b");
        createdPhoto.Sizes.OfType<TPhotoSize>().Select(s => s.Type).ShouldContain("c");

        uploadedObjects.ShouldContain(o => o.FileId == finalPhotoId && o.Suffix == "u" && o.Bytes.Length == 2048);
        uploadedObjects.ShouldContain(o => o.FileId == finalPhotoId && o.Suffix == "b");
        uploadedObjects.ShouldNotContain(o => o.FileId == finalPhotoId && o.Suffix == "a");
        uploadedObjects.ShouldNotContain(o => o.FileId == finalPhotoId && o.Suffix == "c");

        storage.Verify(s => s.DeleteObjectAsync(tempVideoDocId, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Video_only_extracts_frame_generates_all_variants_and_clamps_video_start_ts()
    {
        var mediaHelper = new Mock<IMediaHelper>();
        var storage = new Mock<IStoredFileStorage>();
        var transcoder = new Mock<IVideoTranscoder>();

        const long photoId = 999111;
        var uploadedSuffixes = new List<string?>();

        mediaHelper.Setup(m => m.SaveMediaAsync(It.IsAny<TInputMediaUploadedDocument>(), UserId))
            .ReturnsAsync(new TMessageMediaDocument
            {
                Document = new TDocument
                {
                    Id = photoId,
                    AccessHash = 42,
                    FileReference = new byte[] { 7, 8 },
                    Date = 1700000010,
                    DcId = 2,
                    MimeType = "video/mp4",
                    Size = 5000,
                    Attributes = []
                }
            });

        storage.Setup(s => s.DownloadToFileAsync(photoId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<long, string, CancellationToken>((_, dest, _) => File.WriteAllBytes(dest, CreateFakeMp4Bytes(5000)))
            .ReturnsAsync(true);

        storage.Setup(s => s.UploadEncryptedFileAsync(photoId, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Callback<long, string, CancellationToken, string?>((_, _, _, suffix) => uploadedSuffixes.Add(suffix))
            .Returns(Task.CompletedTask);

        // Non-compliant resolution 1080x1080 -> must transcode (remuxOnly = false)
        var probeCall = 0;
        transcoder.Setup(t => t.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++probeCall == 1
                ? new VideoInfo(1080, 1080, 3, "hevc", 3.0, HasAudio: true, PixelFormat: "yuv420p10le")
                : new VideoInfo(800, 800, 3, "h264", 3.0, HasAudio: false, PixelFormat: "yuv420p"));

        transcoder.Setup(t => t.NormalizeProfileVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), 800, false, It.IsAny<CancellationToken>()))
            .Callback<string, string, int, bool, CancellationToken>((_, dest, _, _, _) =>
                File.WriteAllBytes(dest, CreateFakeMp4Bytes(3333)))
            .ReturnsAsync(true);

        double extractedTs = -1;
        transcoder.Setup(t => t.ExtractFrameAtAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<double>(), 640, It.IsAny<CancellationToken>()))
            .Callback<string, string, double, int, CancellationToken>((_, dest, ts, _, _) =>
            {
                extractedTs = ts;
                WriteTestJpeg(dest, 640, 640, new Rgb24(30, 120, 220));
            })
            .ReturnsAsync(true);

        TPhoto? createdPhoto = null;
        mediaHelper.Setup(m => m.CreatePhotoAsync(UserId, It.IsAny<IPhoto>(), true, 3333, false))
            .Callback<long, IPhoto, bool, int, bool>((_, p, _, _, _) => createdPhoto = (TPhoto)p)
            .Returns(Task.CompletedTask);

        var sut = CreateService(mediaHelper.Object, storage.Object, transcoder.Object, ffmpegAvailable: true);
        var res = await sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            30,
            UserId,
            UserId,
            File: null,
            Video: new TInputFile { Id = 6001, Parts = 2, Name = "clip.mp4", Md5Checksum = "" },
            VideoStartTs: 9.0, // exceeds 3.0s duration -> should clamp to 2.95s
            VideoEmojiMarkup: null,
            IsProfilePhoto: false));

        res.PhotoId.ShouldBe(photoId);
        extractedTs.ShouldBe(2.95, tolerance: 0.001);
        uploadedSuffixes.ShouldContain("u");
        uploadedSuffixes.ShouldContain((string?)null); // base cover JPEG
        uploadedSuffixes.ShouldContain("a");
        uploadedSuffixes.ShouldContain("b");
        uploadedSuffixes.ShouldContain("c");

        createdPhoto.ShouldNotBeNull();
        createdPhoto!.Sizes.OfType<TPhotoStrippedSize>().ShouldContain(s => s.Type == "i" && s.Bytes.Length > 3);
        createdPhoto.Sizes.OfType<TPhotoSize>().Select(s => s.Type).ShouldBe(["a", "b", "c"]);
        var vs = createdPhoto.VideoSizes!.Single().ShouldBeOfType<TVideoSize>();
        vs.Type.ShouldBe("u");
        vs.W.ShouldBe(800);
        vs.H.ShouldBe(800);
        vs.Size.ShouldBe(3333);
        vs.VideoStartTs!.Value.ShouldBe(2.95, tolerance: 0.001);
    }

    [Fact]
    public async Task Video_only_TInputFileBig_uses_SaveMedia_assembly_directly()
    {
        var mediaHelper = new Mock<IMediaHelper>();
        var storage = new Mock<IStoredFileStorage>();
        var transcoder = new Mock<IVideoTranscoder>();
        const long docId = 555777;

        mediaHelper.Setup(m => m.SaveMediaAsync(It.IsAny<TInputMediaUploadedDocument>(), UserId))
            .ReturnsAsync(new TMessageMediaDocument
            {
                Document = new TDocument
                {
                    Id = docId,
                    AccessHash = 88,
                    FileReference = new byte[] { 9, 9 },
                    Date = 1700000020,
                    DcId = 2,
                    MimeType = "video/mp4",
                    Size = 2048,
                    Attributes = []
                }
            });

        storage.Setup(s => s.DownloadToFileAsync(docId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<long, string, CancellationToken>((_, dest, _) => File.WriteAllBytes(dest, CreateFakeMp4Bytes(2048)))
            .ReturnsAsync(true);
        storage.Setup(s => s.UploadEncryptedFileAsync(docId, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);

        transcoder.Setup(t => t.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoInfo(640, 640, 2, "h264", 2.0, HasAudio: false, PixelFormat: "yuv420p"));
        transcoder.Setup(t => t.NormalizeProfileVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), 800, true, It.IsAny<CancellationToken>()))
            .Callback<string, string, int, bool, CancellationToken>((_, dest, _, _, _) =>
                File.WriteAllBytes(dest, CreateFakeMp4Bytes(2000)))
            .ReturnsAsync(true);
        transcoder.Setup(t => t.ExtractFrameAtAsync(
                It.IsAny<string>(), It.IsAny<string>(), 0, 640, It.IsAny<CancellationToken>()))
            .Callback<string, string, double, int, CancellationToken>((_, dest, _, _, _) =>
                WriteTestJpeg(dest, 640, 640, new Rgb24(0, 200, 80)))
            .ReturnsAsync(true);

        mediaHelper.Setup(m => m.CreatePhotoAsync(UserId, It.IsAny<IPhoto>(), true, 2000, true))
            .Returns(Task.CompletedTask);

        var sut = CreateService(mediaHelper.Object, storage.Object, transcoder.Object, ffmpegAvailable: true);
        var res = await sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            40,
            UserId,
            UserId,
            File: null,
            Video: new TInputFileBig { Id = 7001, Parts = 5, Name = "big.mp4" },
            VideoStartTs: -2.0, // negative start ts -> ignored (null)
            VideoEmojiMarkup: null,
            IsProfilePhoto: true));

        res.PhotoId.ShouldBe(docId);
        mediaHelper.Verify(m => m.SavePhotoToFileServerAsync(
            It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<double?>(),
            It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IVideoSize?>(), It.IsAny<bool>()),
            Times.Never);
        ((TPhoto)res.Photo).VideoSizes!.Single().ShouldBeOfType<TVideoSize>().VideoStartTs.ShouldBeNull();
    }

    [Fact]
    public async Task Rejects_video_longer_than_max_duration_and_cleans_up_temp_storage()
    {
        var mediaHelper = new Mock<IMediaHelper>();
        var storage = new Mock<IStoredFileStorage>();
        var transcoder = new Mock<IVideoTranscoder>();
        const long tempDocId = 444222;

        mediaHelper.Setup(m => m.SaveMediaAsync(It.IsAny<TInputMediaUploadedDocument>(), UserId))
            .ReturnsAsync(new TMessageMediaDocument
            {
                Document = new TDocument { Id = tempDocId, Attributes = [] }
            });
        storage.Setup(s => s.DownloadToFileAsync(tempDocId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<long, string, CancellationToken>((_, dest, _) => File.WriteAllBytes(dest, CreateFakeMp4Bytes(1024)))
            .ReturnsAsync(true);
        storage.Setup(s => s.DeleteObjectAsync(tempDocId, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        transcoder.Setup(t => t.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoInfo(640, 640, 15, "h264", 15.0, HasAudio: false, PixelFormat: "yuv420p"));

        var sut = CreateService(mediaHelper.Object, storage.Object, transcoder.Object, ffmpegAvailable: true);

        var ex = await Should.ThrowAsync<RpcException>(() => sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            50,
            UserId,
            UserId,
            new TInputFile { Id = 1, Parts = 1, Name = "cover.jpg" },
            new TInputFile { Id = 2, Parts = 2, Name = "too_long.mp4" },
            VideoStartTs: 1.0,
            VideoEmojiMarkup: null,
            IsProfilePhoto: true)));

        ex.RpcError.Message.ShouldBe("VIDEO_FILE_INVALID");
        mediaHelper.Verify(m => m.CreatePhotoAsync(
            It.IsAny<long>(), It.IsAny<IPhoto>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
        mediaHelper.Verify(m => m.SavePhotoToFileServerAsync(
            It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<double?>(),
            It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IVideoSize?>(), It.IsAny<bool>()),
            Times.Never);
        storage.Verify(s => s.DeleteObjectAsync(tempDocId, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Rejects_corrupt_video_and_invalid_inputs()
    {
        var mediaHelper = new Mock<IMediaHelper>();
        var storage = new Mock<IStoredFileStorage>();
        var transcoder = new Mock<IVideoTranscoder>();
        const long photoId = 333111;

        mediaHelper.Setup(m => m.SaveMediaAsync(It.IsAny<TInputMediaUploadedDocument>(), UserId))
            .ReturnsAsync(new TMessageMediaDocument
            {
                Document = new TDocument
                {
                    Id = photoId,
                    AccessHash = 11,
                    FileReference = ReadOnlyMemory<byte>.Empty,
                    Date = 1700000000,
                    DcId = 2,
                    MimeType = "video/mp4",
                    Size = 128,
                    Attributes = []
                }
            });
        storage.Setup(s => s.DownloadToFileAsync(photoId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<long, string, CancellationToken>((_, dest, _) => File.WriteAllBytes(dest, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }))
            .ReturnsAsync(true);
        storage.Setup(s => s.DeleteObjectAsync(photoId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        transcoder.Setup(t => t.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((VideoInfo?)null);

        var sut = CreateService(mediaHelper.Object, storage.Object, transcoder.Object, ffmpegAvailable: true);

        var missing = await Should.ThrowAsync<RpcException>(() => sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            1, UserId, UserId, null, null, null, null, true)));
        missing.RpcError.Message.ShouldBe("PHOTO_FILE_MISSING");

        var badParts = await Should.ThrowAsync<RpcException>(() => sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            2, UserId, UserId, null, new TInputFile { Id = 99, Parts = 0, Name = "bad.mp4" }, null, null, true)));
        badParts.RpcError.Message.ShouldBe("FILE_PARTS_INVALID");

        var corrupt = await Should.ThrowAsync<RpcException>(() => sut.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
            3, UserId, UserId, null, new TInputFile { Id = 99, Parts = 1, Name = "bad.mp4" }, null, null, true)));
        corrupt.RpcError.Message.ShouldBe("VIDEO_FILE_INVALID");
        storage.Verify(s => s.DeleteObjectAsync(photoId, null, It.IsAny<CancellationToken>()), Times.Once);
        storage.Verify(s => s.DeleteObjectAsync(photoId, "u", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ProfileAvatarImageHelper_generates_abc_jpegs_and_stripped_thumb_respecting_existing_sizes()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"avatar-img-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var src = Path.Combine(workDir, "src.jpg");
            WriteTestJpeg(src, 800, 600, new Rgb24(240, 80, 30));

            var all = ProfileAvatarImageHelper.GenerateThumbnails(src, workDir);
            all.StrippedThumbBytes.ShouldNotBeNull();
            all.StrippedThumbBytes!.Length.ShouldBeGreaterThan(3);
            all.StrippedThumbBytes[0].ShouldBe((byte)1);
            all.Sizes.Select(s => s.Type).ShouldBe(["a", "b", "c"]);

            foreach (var sz in all.Sizes)
            {
                var bytes = File.ReadAllBytes(sz.FilePath);
                bytes.Length.ShouldBe(sz.FileSize);
                bytes[0].ShouldBe((byte)0xFF);
                bytes[1].ShouldBe((byte)0xD8);
            }

            all.Sizes[0].Width.ShouldBe(160);
            all.Sizes[0].Height.ShouldBe(120);
            all.Sizes[1].Width.ShouldBe(320);
            all.Sizes[1].Height.ShouldBe(240);
            all.Sizes[2].Width.ShouldBe(640);
            all.Sizes[2].Height.ShouldBe(480);

            var subset = ProfileAvatarImageHelper.GenerateThumbnails(src, workDir, new HashSet<string> { "a", "c" });
            subset.Sizes.Select(s => s.Type).ShouldBe(["b"]);
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StoredFileStorage_TransformCtrAsync_roundtrips_arbitrary_lengths()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var iv = RandomNumberGenerator.GetBytes(16);
        // Non-multiple of 16 and larger than the 64 KiB internal buffer
        var plaintext = RandomNumberGenerator.GetBytes(150_123);

        await using var plainStream = new MemoryStream(plaintext);
        await using var cipherStream = new MemoryStream();
        await StoredFileStorage.TransformCtrAsync(plainStream, cipherStream, key, iv, CancellationToken.None);

        var ciphertext = cipherStream.ToArray();
        ciphertext.Length.ShouldBe(plaintext.Length);
        ciphertext.ShouldNotBe(plaintext);

        await using var cipherRead = new MemoryStream(ciphertext);
        await using var decryptedStream = new MemoryStream();
        await StoredFileStorage.TransformCtrAsync(cipherRead, decryptedStream, key, iv, CancellationToken.None);

        decryptedStream.ToArray().ShouldBe(plaintext);
    }

    [Fact]
    public async Task Profile_contact_and_channel_handlers_forward_both_file_and_video_to_VideoAvatarService()
    {
        var file = new TInputFile { Id = 1001, Parts = 1, Name = "cover.jpg", Md5Checksum = "m" };
        var video = new TInputFileBig { Id = 1002, Parts = 3, Name = "loop.mp4" };
        var savedPhoto = new TPhoto { Id = 777, FileReference = [], Sizes = [], VideoSizes = [new TVideoSize { Type = "u", W = 640, H = 640, Size = 1234 }] };

        // 1. UploadProfilePhotoHandler
        SaveProfilePhotoInput? profileInput = null;
        var avatarService = new Mock<IVideoAvatarService>();
        avatarService.Setup(s => s.SaveProfilePhotoAsync(It.IsAny<SaveProfilePhotoInput>(), It.IsAny<CancellationToken>()))
            .Callback<SaveProfilePhotoInput, CancellationToken>((inp, _) => profileInput = inp)
            .ReturnsAsync(new SavePhotoResult(777, savedPhoto));

        UploadProfilePhotoCommand? profileCmd = null;
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UploadProfilePhotoCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<UserAggregate, UserId, IExecutionResult>, CancellationToken>((cmd, _) => profileCmd = (UploadProfilePhotoCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        var uploadProfileHandler = new UploadProfilePhotoHandler(
            Mock.Of<IMediaHelper>(),
            commandBus.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IMongoDatabase>(),
            avatarService.Object);

        await InvokeAsync(uploadProfileHandler, UserId, new RequestUploadProfilePhoto
        {
            File = file,
            Video = video,
            VideoStartTs = 1.25
        });

        profileInput.ShouldNotBeNull();
        profileInput!.File.ShouldBe(file);
        profileInput.Video.ShouldBe(video);
        profileInput.VideoStartTs.ShouldBe(1.25);
        profileInput.IsProfilePhoto.ShouldBeTrue();
        profileCmd.ShouldNotBeNull();
        profileCmd!.PhotoId.ShouldBe(777);

        // 2. UploadContactProfilePhotoHandler
        SaveProfilePhotoInput? contactInput = null;
        avatarService.Setup(s => s.SaveProfilePhotoAsync(It.IsAny<SaveProfilePhotoInput>(), It.IsAny<CancellationToken>()))
            .Callback<SaveProfilePhotoInput, CancellationToken>((inp, _) => contactInput = inp)
            .ReturnsAsync(new SavePhotoResult(777, savedPhoto));

        UpdateContactProfilePhotoCommand? contactCmd = null;
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UpdateContactProfilePhotoCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ContactAggregate, ContactId, IExecutionResult>, CancellationToken>((cmd, _) => contactCmd = (UpdateContactProfilePhotoCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        var targetUser = new Mock<IUserReadModel>();
        targetUser.SetupGet(u => u.UserId).Returns(OtherUserId);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(OtherUserId)).ReturnsAsync(targetUser.Object);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetContactQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IContactReadModel>());

        var contactHandler = new UploadContactProfilePhotoHandler(
            commandBus.Object,
            Mock.Of<IMediaHelper>(),
            Mock.Of<IPeerHelper>(),
            queryProcessor.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            userAppService.Object,
            avatarService.Object);

        await InvokeAsync(contactHandler, UserId, new RequestUploadContactProfilePhoto
        {
            UserId = new TInputUser { UserId = OtherUserId, AccessHash = 1 },
            Save = true,
            File = file,
            Video = video,
            VideoStartTs = 0.5
        });

        contactInput.ShouldNotBeNull();
        contactInput!.File.ShouldBe(file);
        contactInput.Video.ShouldBe(video);
        contactInput.IsProfilePhoto.ShouldBeFalse();
        contactCmd.ShouldNotBeNull();
        contactCmd!.PhotoId.ShouldBe(777);

        // 3. Channels.EditPhotoHandler
        SaveProfilePhotoInput? channelInput = null;
        avatarService.Setup(s => s.SaveProfilePhotoAsync(It.IsAny<SaveProfilePhotoInput>(), It.IsAny<CancellationToken>()))
            .Callback<SaveProfilePhotoInput, CancellationToken>((inp, _) => channelInput = inp)
            .ReturnsAsync(new SavePhotoResult(777, savedPhoto));

        EditChannelPhotoCommand? channelCmd = null;
        commandBus.Setup(b => b.PublishAsync(It.IsAny<EditChannelPhotoCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ChannelAggregate, ChannelId, IExecutionResult>, CancellationToken>((cmd, _) => channelCmd = (EditChannelPhotoCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        var countersCollection = new Mock<IMongoCollection<BsonDocument>>();
        countersCollection.Setup(c => c.FindOneAndUpdateAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<UpdateDefinition<BsonDocument>>(),
                It.IsAny<FindOneAndUpdateOptions<BsonDocument, BsonDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BsonDocument("seq", 1L));

        var mongoDb = new Mock<IMongoDatabase>();
        mongoDb.Setup(d => d.GetCollection<BsonDocument>("counters", It.IsAny<MongoCollectionSettings>()))
            .Returns(countersCollection.Object);
        mongoDb.Setup(d => d.GetCollection<BsonDocument>(It.Is<string>(s => s != "counters"), It.IsAny<MongoCollectionSettings>()))
            .Returns(Mock.Of<IMongoCollection<BsonDocument>>());

        var editPhotoHandler = new EditPhotoHandler(
            Mock.Of<IMediaHelper>(),
            commandBus.Object,
            Mock.Of<IRandomHelper>(),
            Mock.Of<IChannelAdminRightsChecker>(),
            mongoDb.Object,
            queryProcessor.Object,
            Mock.Of<IFileReferenceHelper>(),
            avatarService.Object);

        await InvokeAsync(editPhotoHandler, UserId, new RequestEditPhoto
        {
            Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 1 },
            Photo = new TInputChatUploadedPhoto
            {
                File = file,
                Video = video,
                VideoStartTs = 2.0
            }
        });

        channelInput.ShouldNotBeNull();
        channelInput!.File.ShouldBe(file);
        channelInput.Video.ShouldBe(video);
        channelInput.VideoStartTs.ShouldBe(2.0);
        channelInput.IsProfilePhoto.ShouldBeFalse();
        channelCmd.ShouldNotBeNull();
        channelCmd!.PhotoId.ShouldBe(777);
    }

    private static VideoAvatarService CreateService(
        IMediaHelper mediaHelper,
        IStoredFileStorage storage,
        IVideoTranscoder transcoder,
        bool ffmpegAvailable)
    {
        var locator = new Mock<IFfmpegLocator>();
        locator.SetupGet(l => l.IsAvailable).Returns(ffmpegAvailable);
        locator.SetupGet(l => l.FfmpegPath).Returns(ffmpegAvailable ? "/usr/bin/ffmpeg" : null);
        locator.SetupGet(l => l.FfprobePath).Returns(ffmpegAvailable ? "/usr/bin/ffprobe" : null);

        var opts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        opts.SetupGet(o => o.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        return new VideoAvatarService(
            mediaHelper,
            storage,
            transcoder,
            locator.Object,
            opts.Object,
            NullLogger<VideoAvatarService>.Instance);
    }

    private static byte[] CreateFakeMp4Bytes(int length)
    {
        var data = new byte[Math.Max(length, 32)];
        data[4] = (byte)'f';
        data[5] = (byte)'t';
        data[6] = (byte)'y';
        data[7] = (byte)'p';
        data[8] = (byte)'i';
        data[9] = (byte)'s';
        data[10] = (byte)'o';
        data[11] = (byte)'m';
        return data;
    }

    private static void WriteTestJpeg(string path, int width, int height, Rgb24 color)
    {
        using var img = new Image<Rgb24>(width, height, color);
        img.SaveAsJpeg(path);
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
