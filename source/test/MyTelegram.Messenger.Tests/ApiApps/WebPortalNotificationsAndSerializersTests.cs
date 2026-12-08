using System.Buffers;
using MyTelegram.Core;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Schema;
using MyTelegram.Services.Serializers;

namespace MyTelegram.Messenger.Tests.ApiApps;

public class WebPortalNotificationsAndSerializersTests
{
    [Fact]
    public void BuildLoginCodeMessage_russian_matches_exact_utf16_entities_including_emoji_name()
    {
        var built = WebPortalServiceNotificationBuilder.BuildLoginCodeMessage(
            firstName: "Глеб 🚀",
            code: "ac_0RVYaTp0",
            domain: "mytestgram.xie.su",
            brandName: "Testgram",
            langCode: "ru-RU");

        built.Entities.Count.ShouldBe(7);

        string Slice(IMessageEntity e) => built.Message.Substring(e.Offset, e.Length);

        built.Entities[0].ShouldBeOfType<TMessageEntityBold>();
        Slice(built.Entities[0]).ShouldBe("Код подтверждения для сайта.");

        built.Entities[1].ShouldBeOfType<TMessageEntityUrl>();
        Slice(built.Entities[1]).ShouldBe("mytestgram.xie.su");

        built.Entities[2].ShouldBeOfType<TMessageEntityCode>();
        Slice(built.Entities[2]).ShouldBe("ac_0RVYaTp0");

        built.Entities[3].ShouldBeOfType<TMessageEntityBold>();
        Slice(built.Entities[3]).ShouldBe("никому");

        built.Entities[4].ShouldBeOfType<TMessageEntityBold>();
        Slice(built.Entities[4]).ShouldBe("Этот код можно использовать для удаления Вашего аккаунта в Testgram.");

        built.Entities[5].ShouldBeOfType<TMessageEntityUrl>();
        Slice(built.Entities[5]).ShouldBe("mytestgram.xie.su");

        built.Entities[6].ShouldBeOfType<TMessageEntityBold>();
        Slice(built.Entities[6]).ShouldBe("mytestgram.xie.su");
        built.Entities[6].Offset.ShouldBe(built.Entities[5].Offset);
    }

    [Fact]
    public void BuildLoginCodeMessage_english_matches_exact_utf16_entities_with_custom_brand()
    {
        var built = WebPortalServiceNotificationBuilder.BuildLoginCodeMessage(
            firstName: "Alice",
            code: "GbSgf7p2YjY",
            domain: "my.custom.example",
            brandName: "CustomGram",
            langCode: "en");

        built.Entities.Count.ShouldBe(7);
        string Slice(IMessageEntity e) => built.Message.Substring(e.Offset, e.Length);

        Slice(built.Entities[0]).ShouldBe("Web login code.");
        Slice(built.Entities[1]).ShouldBe("my.custom.example");
        Slice(built.Entities[2]).ShouldBe("GbSgf7p2YjY");
        Slice(built.Entities[3]).ShouldBe("anyone");
        Slice(built.Entities[4]).ShouldBe("This code can be used to delete your CustomGram account.");
        Slice(built.Entities[5]).ShouldBe("my.custom.example");
        Slice(built.Entities[6]).ShouldBe("my.custom.example");
    }

    [Fact]
    public void WebPortal_event_serializers_roundtrip_cleanly()
    {
        var loginEv = new WebPortalLoginCodeRequestedEvent(Guid.NewGuid(), 2010001, "ac_0RVYaTp0", "mytestgram.xie.su", "Testgram", "ru");
        var loginSer = new WebPortalLoginCodeRequestedEventDataSerializer();
        var buf1 = new ArrayBufferWriter<byte>();
        loginSer.Serialize(buf1, loginEv);
        loginSer.Deserialize(buf1.WrittenMemory).ShouldBe(loginEv);

        var delEv = new WebPortalDeleteAccountRequestedEvent(Guid.NewGuid(), 2010002, "Switching account");
        var delSer = new WebPortalDeleteAccountRequestedEventDataSerializer();
        var buf2 = new ArrayBufferWriter<byte>();
        delSer.Serialize(buf2, delEv);
        delSer.Deserialize(buf2.WrittenMemory).ShouldBe(delEv);

        var invEv = new ApiAppCacheInvalidatedEvent(10000042);
        var invSer = new ApiAppCacheInvalidatedEventDataSerializer();
        var buf3 = new ArrayBufferWriter<byte>();
        invSer.Serialize(buf3, invEv);
        invSer.Deserialize(buf3.WrittenMemory).ShouldBe(invEv);
    }
}
