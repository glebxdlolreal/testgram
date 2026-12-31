using Moq;
using MyTelegram.Messenger.Services.WebFiles;
using System.Text.Json;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Wallets;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Tests;

public sealed class Layer232SurfaceValidationTests
{
    [RequiresMongoDbFact]
    public async Task Wallet_attaches_live_gifts_to_nonempty_nft_pages_and_history()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").InsertManyAsync([
            new() { NftAddress = "item", Slug = "blue-star-550", Num = 550, Title = "Blue Star" },
            new() { NftAddress = "burned", Burned = true }
        ]);
        TNftItem[] items = [new() { Address = "item" }, new() { Address = "unrelated" },
            new() { Address = "burned" }, new() { Address = "item" }];

        await WalletService.AttachGiftDataAsync(mongo.Database, items);

        items[0].Gift.ShouldBeOfType<TStarGiftUnique>().Slug.ShouldBe("blue-star-550");
        items[1].Gift.ShouldBeNull();
        items[2].Gift.ShouldBeNull();
        items[3].Gift.ShouldBeOfType<TStarGiftUnique>().Num.ShouldBe(550);
    }

    [RequiresMongoDbFact]
    public async Task Wallet_resolves_only_the_matching_gift_and_signs_its_media()
    {
        using var mongo = EmbeddedMongoServer.Start();
        const string origin = "https://testgramnft.xie.su";
        const string path = origin + "/gift/Blue-Star-42";
        await mongo.Database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").InsertOneAsync(
            new() { NftAddress = "item", GiftId = 1, Slug = "Blue-Star-42", Num = 42, Title = "Blue Star" });
        var files = new Mock<IWebFileFetcher>(MockBehavior.Strict);
        files.Setup(x => x.IsAllowed(path + ".json")).Returns(true);
        var registrar = new Mock<IWebFileRegistrar>();
        registrar.Setup(x => x.EnsureRegisteredAsync(1234, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<TVector<IDocumentAttribute>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var signer = new Mock<IWebDocumentUrlSigner>();
        signer.Setup(x => x.Sign(It.IsAny<string>())).Returns(123);
        TNftItem Item(string url) => WalletNftMapper.ToItem(JsonSerializer.SerializeToElement(new
        {
            address = "item", owner_address = "owner", index = "42", content = new { uri = url }
        }))!;
        var item = Item(path + ".json");
        var wrong = Item(origin + "/gift/Blue-Star-43.json");
        foreach (var address in new[] { "other", "item" })
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(new
            {
                gift_address = address, content_url = path + ".json", image = path + ".webp", image_small = path + ".webp",
                lottie = path + ".lottie.json", lottie_tgs = path + ".tgs", lottie_tgs_size = 142,
                attributes = new[] { new { trait_type = "Model", value = "Sky" } }
            });
            files.Setup(x => x.GetAsync(path + ".json", "application/json", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WebFileBody(json, "application/json"));
            await WalletService.AttachGiftDataAsync(mongo.Database, [item, wrong],
                new WalletService.GiftMedia(origin, 1234, files.Object, registrar.Object, signer.Object));
            wrong.Gift.ShouldBeNull();
            if (address == "other")
            {
                item.Gift.ShouldBeNull();
                signer.Verify(x => x.Sign(It.IsAny<string>()), Times.Never);
            }
        }
        item.Gift.ShouldBeOfType<TStarGiftUnique>().GiftAddress.ShouldBe("item");
        item.Attributes!.Single().Value.ShouldBe("Sky");
        item.Extra!.Data.ShouldContain("gift_address");
        item.Lottie!.Size.ShouldBe(142);
        item.Lottie.MimeType.ShouldBe("application/x-tgsticker");
        foreach (var doc in new[] { item.Image, item.ImageSmall, item.Lottie, item.ContentUrl })
            doc.ShouldBeOfType<TWebDocument>().AccessHash.ShouldBe(123);
    }

    [Fact]
    public void Rich_quote_accepts_allowed_recursive_text_and_counts_utf16_units()
    {
        var quote = new TInputReplyToMessage
        {
            QuoteRich = [new TTextBold
            {
                Text = new TTextConcat
                {
                    Texts = [new TTextPlain { Text = "hi" }, new TTextCustomEmoji { DocumentId = 1, Alt = "😀" }]
                }
            }]
        };

        MessageLengthHelper.ValidateQuote(quote);
        MessageLengthHelper.ValidateQuote(new TInputReplyToMessage
        {
            QuoteRich = [new TTextUrl { Text = new TTextPlain { Text = "link" }, Url = "https://example.com" }]
        });
    }

    [Fact]
    public void Rich_quote_rejects_more_than_32_texts_unknown_constructors_and_overlength_content()
    {
        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateQuote(new TInputReplyToMessage
        {
            QuoteRich = new TVector<IRichText>(Enumerable.Repeat<IRichText>(new TTextPlain { Text = "x" }, 33))
        })).Message.ShouldBe("QUOTE_TEXT_INVALID");

        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateQuote(new TInputReplyToMessage
        {
            QuoteRich = [new TTextBold { Text = new TTextImage { DocumentId = 1, W = 1, H = 1 } }]
        })).Message.ShouldBe("QUOTE_TEXT_INVALID");

        Should.Throw<RpcException>(() => MessageLengthHelper.ValidateQuote(new TInputReplyToMessage
        {
            QuoteRich = [new TTextPlain { Text = new string('x', MessageLengthHelper.QuoteLengthMax + 1) }]
        })).Message.ShouldBe("QUOTE_TEXT_INVALID");
    }

    [Fact]
    public void Rich_quote_accepts_the_configured_utf16_limit_across_32_items()
    {
        MessageLengthHelper.ValidateQuote(new TInputReplyToMessage
        {
            QuoteRich = new TVector<IRichText>(Enumerable.Repeat<IRichText>(
                new TTextPlain { Text = new string('x', MessageLengthHelper.QuoteLengthMax / 32) }, 32))
        });
    }

    [Fact]
    public void Channel_decoration_sets_news_state_and_latest_pinned_message()
    {
        var newsChannel = new TChannel { Id = 10 };
        var pinnedChannel = new TChannel { Id = 20 };
        var unpinnedChannel = new TChannel { Id = 30, InNews = true, PinnedMsgId = 99 };

        ChatConverterService.ApplyChannelDecorations(
            [newsChannel, pinnedChannel, unpinnedChannel],
            new HashSet<long> { 10 },
            new Dictionary<long, int> { [20] = 75 });

        newsChannel.InNews.ShouldBeTrue();
        newsChannel.PinnedMsgId.ShouldBeNull();
        pinnedChannel.InNews.ShouldBeFalse();
        pinnedChannel.PinnedMsgId.ShouldBe(75);
        unpinnedChannel.InNews.ShouldBeFalse();
        unpinnedChannel.PinnedMsgId.ShouldBeNull();
    }

    [Fact]
    public void Nft_metadata_maps_direct_media_documents_and_attributes()
    {
        using var json = JsonDocument.Parse("""
        {
          "address": "nft-address",
          "owner_address": "owner-address",
          "index": 7,
          "content": {
            "name": "Gift NFT",
            "image": "https://assets.example/image.webp",
            "image_small": "https://assets.example/small.jpg",
            "uri": "https://assets.example/content.json",
            "lottie": "https://assets.example/animation.tgs",
            "attributes": [{ "trait_type": "Series", "value": 2 }]
          }
        }
        """);

        var item = WalletNftMapper.ToItem(json.RootElement).ShouldBeOfType<TNftItem>();
        item.Image.ShouldBeOfType<TWebDocumentNoProxy>().MimeType.ShouldBe("image/webp");
        item.ImageSmall.ShouldBeOfType<TWebDocumentNoProxy>().MimeType.ShouldBe("image/jpeg");
        item.ContentUrl.ShouldBeOfType<TWebDocumentNoProxy>().MimeType.ShouldBe("application/json");
        item.Lottie.ShouldBeOfType<TWebDocumentNoProxy>().MimeType.ShouldBe("application/x-tgsticker");
        item.Attributes!.Single().Value.ShouldBe("2");
    }

    [Fact]
    public void Wallet_history_maps_typed_peers_and_keeps_unknown_operations_unsupported()
    {
        var registry = new WalletRegistryAggregate(WalletRegistryId.Testnet);
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();
        using var json = JsonDocument.Parse("""
        {
          "peer": { "type": "channel", "channel_id": 42, "address": "channel-wallet", "domain": "channel.ton" }
        }
        """);

        var peer = WalletTransactionMapper.ToPeer(json.RootElement, registry, userIds, channelIds);

        peer.ShouldBeOfType<TWalletTransactionPeerChannel>().ChannelId.ShouldBe(42);
        channelIds.ShouldContain(42);
        using var unknown = JsonDocument.Parse("""
        { "peer": { "type": "future-operation" } }
        """);
        WalletTransactionMapper.ToPeer(unknown.RootElement, registry, userIds, channelIds)
            .ShouldBeOfType<TWalletTransactionPeerUnsupported>();

        using var gift = JsonDocument.Parse("""
        { "peer": { "type": "telegram_gift", "own_profile": true } }
        """);
        WalletTransactionMapper.ToPeer(gift.RootElement, registry, userIds, channelIds)
            .ShouldBeOfType<TWalletTransactionPeerTelegramGift>().OwnProfile.ShouldBeTrue();
    }
}
