using MyTelegram.Messenger.Services.PaidMedia;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace MyTelegram.Messenger.Services.Photos;

public sealed record GeneratedAvatarThumb(string Type, string FilePath, int Width, int Height, int FileSize);

public sealed record GeneratedAvatarThumbnails(
    IReadOnlyList<GeneratedAvatarThumb> Sizes,
    byte[]? StrippedThumbBytes);

/// <summary>
/// Builds standard Telegram profile/chat avatar JPEG sizes (<c>a</c>=160, <c>b</c>=320, <c>c</c>=640)
/// and stripped thumbnail (<c>i</c>, 40x40) from a cover frame or image file.
/// </summary>
public static class ProfileAvatarImageHelper
{
    private static readonly (string Type, int MaxSide, int Quality)[] AvatarSpecs =
    [
        ("a", 160, 82),
        ("b", 320, 85),
        ("c", 640, 87)
    ];

    public static GeneratedAvatarThumbnails GenerateThumbnails(string sourceImagePath, string outputDirectory,
        IReadOnlySet<string>? existingSizeTypes = null)
    {
        var sourceBytes = File.ReadAllBytes(sourceImagePath);
        var stripped = PaidMediaHelper.TryCreateStrippedThumb(sourceBytes);

        using var sourceImage = Image.Load(sourceBytes);
        var results = new List<GeneratedAvatarThumb>(AvatarSpecs.Length);

        foreach (var (type, maxSide, quality) in AvatarSpecs)
        {
            if (existingSizeTypes != null && existingSizeTypes.Contains(type))
            {
                continue;
            }

            using var clone = sourceImage.Clone(ctx =>
            {
                if (sourceImage.Width > maxSide || sourceImage.Height > maxSide)
                {
                    ctx.Resize(new ResizeOptions
                    {
                        Size = new Size(maxSide, maxSide),
                        Mode = ResizeMode.Max
                    });
                }
            });

            var outPath = Path.Combine(outputDirectory, $"thumb_{type}.jpg");
            clone.Save(outPath, new JpegEncoder { Quality = quality });
            var fileLength = (int)new FileInfo(outPath).Length;
            results.Add(new GeneratedAvatarThumb(type, outPath, clone.Width, clone.Height, fileLength));
        }

        return new GeneratedAvatarThumbnails(results, stripped);
    }

    public static byte[]? TryCreateStrippedThumbFromFile(string imagePath)
    {
        try
        {
            if (!File.Exists(imagePath))
            {
                return null;
            }

            return PaidMediaHelper.TryCreateStrippedThumb(File.ReadAllBytes(imagePath));
        }
        catch
        {
            return null;
        }
    }
}
