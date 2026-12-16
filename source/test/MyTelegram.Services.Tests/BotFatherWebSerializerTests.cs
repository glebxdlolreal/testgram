using CommunityToolkit.HighPerformance.Buffers;
using MyTelegram.Core;
using MyTelegram.Services.Serializers;

namespace MyTelegram.Services.Tests;

public sealed class BotFatherWebSerializerTests
{
    [Fact]
    public void Round_trip_uses_raw_json_without_tl_bytes_prefix()
    {
        var request = new BotFatherWebRequest(
            Guid.NewGuid(),
            1474613243,
            1_735_000_000,
            new BotFatherCommand("settings", 123, "value", "extra", "ru", "Default", true,
                new BotFatherAppDraft("Title", "Description", "https://example.org/", "demo")));
        var serializer = new BotFatherWebSerializer();

        using var writer = new ArrayPoolBufferWriter<byte>();
        serializer.Serialize(writer, request);

        writer.WrittenSpan[0].ShouldBe((byte)'{');
        serializer.Deserialize(writer.WrittenMemory).ShouldBe(request);
    }
}
