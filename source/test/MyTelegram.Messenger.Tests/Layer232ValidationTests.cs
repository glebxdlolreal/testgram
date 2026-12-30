using MyTelegram.Messenger.Services.Themes;
using Microsoft.Extensions.Configuration;
using Moq;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Wallets;
using MyTelegram.Schema;
using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Tests;

public sealed class Layer232ValidationTests
{
    [Fact]
    public void A_collection_pin_does_not_limit_exports_to_that_gift()
    {
        var config = new ConfigurationManager { ["App:GiftIssuer:Enabled"] = "true", ["App:GiftIssuer:GiftId"] = "1" };
        var features = new Mock<IAppConfigHelper>();
        features.Setup(f => f.GetAppConfig()).Returns(new TJsonObject { Value = [
            new TJsonObjectValue { Key = "stars_gifts_enabled", Value = new TJsonBool { Value = true } },
            new TJsonObjectValue { Key = "wallet_available", Value = new TJsonBool { Value = true } }
        ] });
        using var issuer = new GiftIssuer(config, features.Object);
        issuer.Supports(1).ShouldBeTrue();
        issuer.Supports(5936013938331222567).ShouldBeTrue();
        issuer.Supports(long.MaxValue).ShouldBeTrue();
        issuer.Supports(0).ShouldBeFalse();
        config["App:GiftIssuer:Enabled"] = "false";
        issuer.Supports(1).ShouldBeFalse();
    }

    [Fact]
    public void Theme_requires_content_and_allows_six_emojis()
    {
        var theme = new TShareThemeEmojiBackdrop { Emojis = [] };
        Should.Throw<RpcException>(() => ShareThemeStore.Validate(theme)).Message.ShouldBe("SHARE_THEME_INVALID");
        for (var i = 0; i < 6; ++i) theme.Emojis.Add(new TReactionCustomEmoji { DocumentId = i + 1 });
        ShareThemeStore.Validate(theme);
        theme.Emojis.Add(new TReactionEmoji { Emoticon = "\U0001f600" });
        Should.Throw<RpcException>(() => ShareThemeStore.Validate(theme)).Message.ShouldBe("REACTIONS_TOO_MANY");
    }

    [Fact]
    public void Card_rejects_duplicates_unknown_background_and_nonfinite_coordinates()
    {
        var coordinates = new TMediaAreaCoordinates { X = 20, Y = 60, W = 15, H = 15 };
        var sticker = new TInputWalletCardSticker { NftAddress = "first", Coordinates = coordinates };
        var request = new RequestSetCardStickers { Stickers = [sticker], BgNftAddress = "second" };
        Should.Throw<RpcException>(() => WalletService.ValidateCard(request));
        request.BgNftAddress = "first";
        WalletService.ValidateCard(request).Single().Coordinates.ShouldBeSameAs(coordinates);
        request.Stickers.Add(sticker);
        Should.Throw<RpcException>(() => WalletService.ValidateCard(request));
        request.Stickers = [sticker];
        coordinates.Rotation = double.NaN;
        Should.Throw<RpcException>(() => WalletService.ValidateCard(request));
    }
}
