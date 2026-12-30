using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.Schema.Serializer;

/// <summary>
/// Comprehensive backward-compatibility tests for all Layer 221–236 -> Layer 237
/// MongoDB/persisted TL deserialization shims in <see cref="SerializerObjectMappings"/>
/// and <see cref="LegacyTlDeserializers"/>.
/// </summary>
public sealed class LegacyLayer237CompatTests
{
    private const uint VectorCid = 0x1cb5c415;
    private const uint LegacyReplyInlineMarkupCid = 0x48a30254;
    private const uint KeyboardButtonRowCid = 0x77608b83;

    // ---------------------------------------------------------------------------------------------
    // 1. Legacy TReplyInlineMarkup#48a30254 with ALL L224 style-flagged inline buttons
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void LegacyReplyInlineMarkup_L224StyleFlaggedButtons_DeserializesToNativeL237AndRoundTrips()
    {
        var primaryStyle = new TKeyboardButtonStyle { BgPrimary = true, Icon = 5368324170671202286L };
        var dangerStyle = new TKeyboardButtonStyle { BgDanger = true };
        var successStyle = new TKeyboardButtonStyle { BgSuccess = true, Icon = 999888777L };
        var callbackPayload = Encoding.UTF8.GetBytes("cb:approve:42");
        var inputBot = new TInputUser { UserId = 777000, AccessHash = 1234567890L };
        var inputProfileUser = new TInputUser { UserId = 888000, AccessHash = 9876543210L };

        var writer = new ArrayBufferWriter<byte>();
        writer.Write(LegacyReplyInlineMarkupCid);
        writer.Write(VectorCid);
        writer.Write(3); // 3 rows

        // Row 0: Url (styled), Callback (styled + requiresPassword), Buy (styled), SwitchInline (styled + samePeer + peerTypes)
        WriteLegacyRowHeader(writer, 4);

        // 1. Url #d80c25ec (with style)
        writer.Write(0xd80c25ecu);
        writer.Write(1 << 10);
        writer.Write(primaryStyle);
        writer.Write("Open Site");
        writer.Write("https://example.org/l224");

        // 2. Callback #e62bc960 (requiresPassword=bit0 + style=bit10)
        writer.Write(0xe62bc960u);
        writer.Write((1 << 0) | (1 << 10));
        writer.Write(dangerStyle);
        writer.Write("Confirm");
        writer.Write(callbackPayload);

        // 3. Buy #3fa53905 (with style)
        writer.Write(0x3fa53905u);
        writer.Write(1 << 10);
        writer.Write(successStyle);
        writer.Write("Pay 100 Stars");

        // 4. SwitchInline #991399fc (samePeer=bit0 + peerTypes=bit1 + style=bit10)
        writer.Write(0x991399fcu);
        writer.Write((1 << 0) | (1 << 1) | (1 << 10));
        writer.Write(primaryStyle);
        writer.Write("Share Inline");
        writer.Write("search_query");
        writer.Write(new TVector<IInlineQueryPeerType> { new TInlineQueryPeerTypePM(), new TInlineQueryPeerTypeChat() });

        // Row 1: Game (unstyled), WebView (styled), UrlAuth (styled + fwdText), Copy (styled), UserProfile (unstyled)
        WriteLegacyRowHeader(writer, 5);

        // 5. Game #89c590f9 (no style)
        writer.Write(0x89c590f9u);
        writer.Write(0);
        writer.Write("Play Game");

        // 6. WebView #e846b1a0 (with style)
        writer.Write(0xe846b1a0u);
        writer.Write(1 << 10);
        writer.Write(primaryStyle);
        writer.Write("Launch MiniApp");
        writer.Write("https://miniapp.example.org");

        // 7. UrlAuth #f51006f9 (fwdText=bit0 + style=bit10)
        writer.Write(0xf51006f9u);
        writer.Write((1 << 0) | (1 << 10));
        writer.Write(successStyle);
        writer.Write("Login");
        writer.Write("Login (forwarded)");
        writer.Write("https://auth.example.org");
        writer.Write(4242);

        // 8. Copy #bcc4af10 (with style)
        writer.Write(0xbcc4af10u);
        writer.Write(1 << 10);
        writer.Write(dangerStyle);
        writer.Write("Copy Code");
        writer.Write("PROMO-237");

        // 9. UserProfile #c0fd5d09 (no style)
        writer.Write(0xc0fd5d09u);
        writer.Write(0);
        writer.Write("View Profile");
        writer.Write(555123456L);

        // Row 2: InputUrlAuth (requestWriteAccess + fwdText + style) and InputUserProfile (with style)
        WriteLegacyRowHeader(writer, 2);

        // 10. InputUrlAuth #68013e72 (requestWriteAccess=bit0 + fwdText=bit1 + style=bit10)
        writer.Write(0x68013e72u);
        writer.Write((1 << 0) | (1 << 1) | (1 << 10));
        writer.Write(primaryStyle);
        writer.Write("Input Auth");
        writer.Write("Input Auth Fwd");
        writer.Write("https://input-auth.example.org");
        writer.Write(inputBot);

        // 11. InputUserProfile #7d5e07c7 (with style)
        writer.Write(0x7d5e07c7u);
        writer.Write(1 << 10);
        writer.Write(successStyle);
        writer.Write("Input Profile");
        writer.Write(inputProfileUser);

        var rawLegacyBytes = writer.WrittenSpan.ToArray();

        // Deserialize via IReplyMarkup interface
        var markup = rawLegacyBytes.ToTObject<IReplyMarkup>().ShouldBeOfType<TReplyInlineMarkup>();
        markup.ConstructorId.ShouldBe(0xb2b15770u); // Native L237 TReplyInlineMarkup
        markup.Rows.Count.ShouldBe(3);

        var row0 = markup.Rows[0].ShouldBeOfType<TKeyboardInlineButtonRow>();
        row0.Buttons.Count.ShouldBe(4);

        var urlBtn = row0.Buttons[0].ShouldBeOfType<TKeyboardInlineButton>();
        urlBtn.Text.ShouldBe("Open Site");
        AssertStyle(urlBtn.Style, bgPrimary: true, bgDanger: false, bgSuccess: false, icon: 5368324170671202286L);
        urlBtn.Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://example.org/l224");

        var cbBtn = row0.Buttons[1].ShouldBeOfType<TKeyboardInlineButton>();
        cbBtn.Text.ShouldBe("Confirm");
        AssertStyle(cbBtn.Style, bgPrimary: false, bgDanger: true, bgSuccess: false, icon: null);
        var cbType = cbBtn.Type.ShouldBeOfType<TInlineButtonTypeCallback>();
        cbType.RequiresPassword.ShouldBeTrue();
        cbType.Data.ToArray().ShouldBe(callbackPayload);

        var buyBtn = row0.Buttons[2].ShouldBeOfType<TKeyboardInlineButton>();
        buyBtn.Text.ShouldBe("Pay 100 Stars");
        AssertStyle(buyBtn.Style, bgPrimary: false, bgDanger: false, bgSuccess: true, icon: 999888777L);
        buyBtn.Type.ShouldBeOfType<TInlineButtonTypeBuy>();

        var swBtn = row0.Buttons[3].ShouldBeOfType<TKeyboardInlineButton>();
        swBtn.Text.ShouldBe("Share Inline");
        AssertStyle(swBtn.Style, bgPrimary: true, bgDanger: false, bgSuccess: false, icon: 5368324170671202286L);
        var swType = swBtn.Type.ShouldBeOfType<TInlineButtonTypeSwitchInline>();
        swType.SamePeer.ShouldBeTrue();
        swType.Query.ShouldBe("search_query");
        swType.PeerTypes.ShouldNotBeNull();
        swType.PeerTypes!.Count.ShouldBe(2);
        swType.PeerTypes[0].ShouldBeOfType<TInlineQueryPeerTypePM>();
        swType.PeerTypes[1].ShouldBeOfType<TInlineQueryPeerTypeChat>();

        var row1 = markup.Rows[1].ShouldBeOfType<TKeyboardInlineButtonRow>();
        row1.Buttons.Count.ShouldBe(5);

        var gameBtn = row1.Buttons[0].ShouldBeOfType<TKeyboardInlineButton>();
        gameBtn.Text.ShouldBe("Play Game");
        gameBtn.Style.ShouldBeNull();
        gameBtn.Type.ShouldBeOfType<TInlineButtonTypeGame>();

        var webViewBtn = row1.Buttons[1].ShouldBeOfType<TKeyboardInlineButton>();
        webViewBtn.Text.ShouldBe("Launch MiniApp");
        AssertStyle(webViewBtn.Style, bgPrimary: true, bgDanger: false, bgSuccess: false, icon: 5368324170671202286L);
        webViewBtn.Type.ShouldBeOfType<TInlineButtonTypeWebView>().Url.ShouldBe("https://miniapp.example.org");

        var urlAuthBtn = row1.Buttons[2].ShouldBeOfType<TKeyboardInlineButton>();
        urlAuthBtn.Text.ShouldBe("Login");
        AssertStyle(urlAuthBtn.Style, bgPrimary: false, bgDanger: false, bgSuccess: true, icon: 999888777L);
        var urlAuthType = urlAuthBtn.Type.ShouldBeOfType<TInlineButtonTypeUrlAuth>();
        urlAuthType.FwdText.ShouldBe("Login (forwarded)");
        urlAuthType.Url.ShouldBe("https://auth.example.org");
        urlAuthType.ButtonId.ShouldBe(4242);

        var copyBtn = row1.Buttons[3].ShouldBeOfType<TKeyboardInlineButton>();
        copyBtn.Text.ShouldBe("Copy Code");
        AssertStyle(copyBtn.Style, bgPrimary: false, bgDanger: true, bgSuccess: false, icon: null);
        copyBtn.Type.ShouldBeOfType<TInlineButtonTypeCopy>().CopyText.ShouldBe("PROMO-237");

        var profileBtn = row1.Buttons[4].ShouldBeOfType<TKeyboardInlineButton>();
        profileBtn.Text.ShouldBe("View Profile");
        profileBtn.Style.ShouldBeNull();
        profileBtn.Type.ShouldBeOfType<TInlineButtonTypeUserProfile>().UserId.ShouldBe(555123456L);

        var row2 = markup.Rows[2].ShouldBeOfType<TKeyboardInlineButtonRow>();
        row2.Buttons.Count.ShouldBe(2);

        var inputUrlAuthBtn = row2.Buttons[0].ShouldBeOfType<TKeyboardInlineButton>();
        inputUrlAuthBtn.Text.ShouldBe("Input Auth");
        var inputUrlAuthType = inputUrlAuthBtn.Type.ShouldBeOfType<TInputInlineButtonTypeUrlAuth>();
        inputUrlAuthType.RequestWriteAccess.ShouldBeTrue();
        inputUrlAuthType.FwdText.ShouldBe("Input Auth Fwd");
        inputUrlAuthType.Url.ShouldBe("https://input-auth.example.org");
        inputUrlAuthType.Bot.ShouldBeOfType<TInputUser>().UserId.ShouldBe(777000L);

        var inputProfileBtn = row2.Buttons[1].ShouldBeOfType<TKeyboardInlineButton>();
        inputProfileBtn.Text.ShouldBe("Input Profile");
        var inputProfileType = inputProfileBtn.Type.ShouldBeOfType<TInputInlineButtonTypeUserProfile>();
        inputProfileType.UserId.ShouldBeOfType<TInputUser>().UserId.ShouldBe(888000L);

        // Native L237 re-serialization round-trip must preserve every button & style identically
        var nativeL237Bytes = markup.ToBytes();
        BinaryPrimitives.ReadUInt32LittleEndian(nativeL237Bytes).ShouldBe(0xb2b15770u);
        var roundTripped = nativeL237Bytes.ToTObject<IReplyMarkup>().ShouldBeOfType<TReplyInlineMarkup>();
        roundTripped.Rows.Count.ShouldBe(3);
        roundTripped.Rows[0].Buttons.Count.ShouldBe(4);
        roundTripped.Rows[1].Buttons.Count.ShouldBe(5);
        roundTripped.Rows[2].Buttons.Count.ShouldBe(2);
        roundTripped.Rows[0].Buttons[1].Type.ShouldBeOfType<TInlineButtonTypeCallback>().Data.ToArray().ShouldBe(callbackPayload);
        roundTripped.Rows[1].Buttons[3].Type.ShouldBeOfType<TInlineButtonTypeCopy>().CopyText.ShouldBe("PROMO-237");
    }

    // ---------------------------------------------------------------------------------------------
    // 2. Legacy TReplyInlineMarkup#48a30254 with ALL L221 pre-style inline buttons
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void LegacyReplyInlineMarkup_L221PreStyleButtons_DeserializesToNativeL237()
    {
        var callbackPayload = Encoding.UTF8.GetBytes("cb:legacy221");
        var inputBot = new TInputUser { UserId = 111222L, AccessHash = 333444L };
        var inputProfile = new TInputUser { UserId = 555666L, AccessHash = 777888L };

        var writer = new ArrayBufferWriter<byte>();
        writer.Write(LegacyReplyInlineMarkupCid);
        writer.Write(VectorCid);
        writer.Write(2); // 2 rows

        // Row 0: Url, Callback, Buy, SwitchInline, Game, WebView (all L221 pre-style CIDs)
        WriteLegacyRowHeader(writer, 6);

        // 1. Url #258aff05 (no flags)
        writer.Write(0x258aff05u);
        writer.Write("Old Url");
        writer.Write("https://legacy221.example.org");

        // 2. Callback #35bbdb6b (flags without style bit)
        writer.Write(0x35bbdb6bu);
        writer.Write(1 << 0); // requiresPassword=true
        writer.Write("Old Callback");
        writer.Write(callbackPayload);

        // 3. Buy #afd93fbb (no flags)
        writer.Write(0xafd93fbbu);
        writer.Write("Old Buy");

        // 4. SwitchInline #93b9fbb5 (samePeer=false, peerTypes=bit1)
        writer.Write(0x93b9fbb5u);
        writer.Write(1 << 1);
        writer.Write("Old Switch");
        writer.Write("q221");
        writer.Write(new TVector<IInlineQueryPeerType> { new TInlineQueryPeerTypeBroadcast() });

        // 5. Game #50f41ccf (no flags)
        writer.Write(0x50f41ccfu);
        writer.Write("Old Game");

        // 6. WebView #13767230 (no flags)
        writer.Write(0x13767230u);
        writer.Write("Old WebView");
        writer.Write("https://old-webview.example.org");

        // Row 1: UrlAuth, Copy, UserProfile, InputUrlAuth, InputUserProfile (all L221 pre-style CIDs)
        WriteLegacyRowHeader(writer, 5);

        // 7. UrlAuth #10b78d29 (no fwdText)
        writer.Write(0x10b78d29u);
        writer.Write(0);
        writer.Write("Old Auth");
        writer.Write("https://old-auth.example.org");
        writer.Write(99);

        // 8. Copy #75d2698e (no flags)
        writer.Write(0x75d2698eu);
        writer.Write("Old Copy");
        writer.Write("COPY-221");

        // 9. UserProfile #308660c1 (no flags)
        writer.Write(0x308660c1u);
        writer.Write("Old Profile");
        writer.Write(987654321L);

        // 10. InputUrlAuth #d02e7fd4 (requestWriteAccess=true, fwdText=bit1)
        writer.Write(0xd02e7fd4u);
        writer.Write((1 << 0) | (1 << 1));
        writer.Write("Old InputAuth");
        writer.Write("Old Fwd");
        writer.Write("https://old-input-auth.example.org");
        writer.Write(inputBot);

        // 11. InputUserProfile #e988037b (no flags)
        writer.Write(0xe988037bu);
        writer.Write("Old InputProfile");
        writer.Write(inputProfile);

        var bytes = writer.WrittenSpan.ToArray();
        var markup = bytes.ToTObject<IReplyMarkup>().ShouldBeOfType<TReplyInlineMarkup>();
        markup.Rows.Count.ShouldBe(2);

        var r0 = markup.Rows[0].ShouldBeOfType<TKeyboardInlineButtonRow>();
        r0.Buttons.Count.ShouldBe(6);
        r0.Buttons.All(b => b.Style == null).ShouldBeTrue();
        r0.Buttons[0].Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://legacy221.example.org");
        var cb = r0.Buttons[1].Type.ShouldBeOfType<TInlineButtonTypeCallback>();
        cb.RequiresPassword.ShouldBeTrue();
        cb.Data.ToArray().ShouldBe(callbackPayload);
        r0.Buttons[2].Type.ShouldBeOfType<TInlineButtonTypeBuy>();
        var sw = r0.Buttons[3].Type.ShouldBeOfType<TInlineButtonTypeSwitchInline>();
        sw.SamePeer.ShouldBeFalse();
        sw.Query.ShouldBe("q221");
        sw.PeerTypes!.Single().ShouldBeOfType<TInlineQueryPeerTypeBroadcast>();
        r0.Buttons[4].Type.ShouldBeOfType<TInlineButtonTypeGame>();
        r0.Buttons[5].Type.ShouldBeOfType<TInlineButtonTypeWebView>().Url.ShouldBe("https://old-webview.example.org");

        var r1 = markup.Rows[1].ShouldBeOfType<TKeyboardInlineButtonRow>();
        r1.Buttons.Count.ShouldBe(5);
        r1.Buttons.All(b => b.Style == null).ShouldBeTrue();
        var ua = r1.Buttons[0].Type.ShouldBeOfType<TInlineButtonTypeUrlAuth>();
        ua.FwdText.ShouldBeNull();
        ua.Url.ShouldBe("https://old-auth.example.org");
        ua.ButtonId.ShouldBe(99);
        r1.Buttons[1].Type.ShouldBeOfType<TInlineButtonTypeCopy>().CopyText.ShouldBe("COPY-221");
        r1.Buttons[2].Type.ShouldBeOfType<TInlineButtonTypeUserProfile>().UserId.ShouldBe(987654321L);
        var iua = r1.Buttons[3].Type.ShouldBeOfType<TInputInlineButtonTypeUrlAuth>();
        iua.RequestWriteAccess.ShouldBeTrue();
        iua.FwdText.ShouldBe("Old Fwd");
        iua.Bot.ShouldBeOfType<TInputUser>().UserId.ShouldBe(111222L);
        r1.Buttons[4].Type.ShouldBeOfType<TInputInlineButtonTypeUserProfile>().UserId.ShouldBeOfType<TInputUser>().UserId.ShouldBe(555666L);
    }

    [Fact]
    public void LegacyReplyInlineMarkup_DefensiveFallbackAndMixedNativeButton_DeserializesCleanly()
    {
        var nativeInlineBtn = new TKeyboardInlineButton
        {
            Text = "Native L237",
            Type = new TInlineButtonTypeUrl { Url = "https://native.example.org" }
        };

        var writer = new ArrayBufferWriter<byte>();
        writer.Write(LegacyReplyInlineMarkupCid);
        writer.Write(VectorCid);
        writer.Write(1); // 1 row
        WriteLegacyRowHeader(writer, 3);

        // SimpleWebView fallback inside inline markup -> TInlineButtonTypeWebView
        writer.Write(0xa0c0505cu);
        writer.Write("Fallback WebView");
        writer.Write("https://fallback.example.org");

        // Default keyboardButton fallback inside inline markup -> TInlineButtonTypeDisabled
        writer.Write(0xa2fa4880u);
        writer.Write("Disabled Fallback");

        // Native L237 TKeyboardInlineButton#11c1a322
        writer.Write(nativeInlineBtn);

        var markup = writer.WrittenSpan.ToArray().ToTObject<TReplyInlineMarkup>();
        markup.Rows.Count.ShouldBe(1);
        var buttons = markup.Rows[0].Buttons;
        buttons.Count.ShouldBe(3);
        buttons[0].Type.ShouldBeOfType<TInlineButtonTypeWebView>().Url.ShouldBe("https://fallback.example.org");
        buttons[1].Text.ShouldBe("Disabled Fallback");
        buttons[1].Type.ShouldBeOfType<TInlineButtonTypeDisabled>();
        buttons[2].Text.ShouldBe("Native L237");
        buttons[2].Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://native.example.org");
    }

    // ---------------------------------------------------------------------------------------------
    // 3. Legacy L224 & L221 TReplyKeyboardMarkup with ALL reply buttons
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void LegacyReplyKeyboardMarkup_L224AndL221Buttons_DeserializesToNativeL237AndRoundTrips()
    {
        var style = new TKeyboardButtonStyle { BgPrimary = true, Icon = 12345L };
        var peerTypeUser = new TRequestPeerTypeUser { Bot = false, Premium = true };
        var peerTypeChat = new TRequestPeerTypeChat { Creator = true };

        var writer = new ArrayBufferWriter<byte>();
        writer.Write(0x85dd99d1u); // TReplyKeyboardMarkup
        // Flags: Resize(bit0) | Persistent(bit4) | Placeholder(bit3)
        writer.Write((1 << 0) | (1 << 3) | (1 << 4));
        writer.Write(VectorCid);
        writer.Write(2); // Row 0 = L224 style-flagged, Row 1 = L221 pre-style

        // Row 0: L224 style-flagged reply buttons (all 7 CIDs: Default, RequestPhone, RequestGeoLocation, RequestPoll, RequestPeer, SimpleWebView, InputRequestPeer)
        WriteLegacyRowHeader(writer, 7);

        // 1. Default #7d170cff (styled)
        writer.Write(0x7d170cffu);
        writer.Write(1 << 10);
        writer.Write(style);
        writer.Write("Hello");

        // 2. RequestPhone #417efd8f (styled)
        writer.Write(0x417efd8fu);
        writer.Write(1 << 10);
        writer.Write(style);
        writer.Write("Share Phone");

        // 3. RequestGeoLocation #aa40f94d (unstyled)
        writer.Write(0xaa40f94du);
        writer.Write(0);
        writer.Write("Share Location");

        // 4. RequestPoll #7a11d782 (quiz=true bit0 + style bit10)
        writer.Write(0x7a11d782u);
        writer.Write((1 << 0) | (1 << 10));
        writer.Write(style);
        writer.Write(true);
        writer.Write("Create Quiz");

        // 5. RequestPeer #5b0f15f5 (styled)
        writer.Write(0x5b0f15f5u);
        writer.Write(1 << 10);
        writer.Write(style);
        writer.Write("Pick User");
        writer.Write(7);
        writer.Write(peerTypeUser);
        writer.Write(3);

        // 6. SimpleWebView #e15c4370 (styled)
        writer.Write(0xe15c4370u);
        writer.Write(1 << 10);
        writer.Write(style);
        writer.Write("Open App");
        writer.Write("https://reply-webview.example.org");

        // 7. InputRequestPeer #02b78156 (nameRequested=bit0, usernameRequested=bit1, photoRequested=bit2, style=bit10)
        writer.Write(0x02b78156u);
        writer.Write((1 << 0) | (1 << 1) | (1 << 2) | (1 << 10));
        writer.Write(style);
        writer.Write("Input Pick Chat");
        writer.Write(8);
        writer.Write(peerTypeChat);
        writer.Write(5);

        // Row 1: L221 pre-style reply buttons (all 7 CIDs)
        WriteLegacyRowHeader(writer, 7);

        // 1. Default #a2fa4880
        writer.Write(0xa2fa4880u);
        writer.Write("Old Default");

        // 2. RequestPhone #b16a6c29
        writer.Write(0xb16a6c29u);
        writer.Write("Old Phone");

        // 3. RequestGeoLocation #fc796b3f
        writer.Write(0xfc796b3fu);
        writer.Write("Old Geo");

        // 4. RequestPoll #bbc7515d (quiz=false bit0 set)
        writer.Write(0xbbc7515du);
        writer.Write(1 << 0);
        writer.Write(false);
        writer.Write("Old Poll");

        // 5. RequestPeer #53d7bfd8
        writer.Write(0x53d7bfd8u);
        writer.Write("Old Peer");
        writer.Write(11);
        writer.Write(peerTypeUser);
        writer.Write(2);

        // 6. SimpleWebView #a0c0505c
        writer.Write(0xa0c0505cu);
        writer.Write("Old SimpleWebView");
        writer.Write("https://old-simple.example.org");

        // 7. InputRequestPeer #c9662d05 (nameRequested=bit0 only)
        writer.Write(0xc9662d05u);
        writer.Write(1 << 0);
        writer.Write("Old InputPeer");
        writer.Write(12);
        writer.Write(peerTypeChat);
        writer.Write(4);

        // Placeholder (bit 3 on TReplyKeyboardMarkup)
        writer.Write("Type something...");

        var bytes = writer.WrittenSpan.ToArray();
        var markup = bytes.ToTObject<IReplyMarkup>().ShouldBeOfType<TReplyKeyboardMarkup>();
        markup.Resize.ShouldBeTrue();
        markup.Persistent.ShouldBeTrue();
        markup.Placeholder.ShouldBe("Type something...");
        markup.Rows.Count.ShouldBe(2);

        // Verify L224 row
        var l224Row = markup.Rows[0].ShouldBeOfType<TKeyboardButtonRow>();
        l224Row.Buttons.Count.ShouldBe(7);

        var b0 = l224Row.Buttons[0].ShouldBeOfType<TKeyboardButton>();
        b0.Text.ShouldBe("Hello");
        AssertStyle(b0.Style, bgPrimary: true, bgDanger: false, bgSuccess: false, icon: 12345L);
        b0.Type.ShouldBeOfType<TButtonTypeDefault>();

        var b1 = l224Row.Buttons[1].ShouldBeOfType<TKeyboardButton>();
        b1.Text.ShouldBe("Share Phone");
        b1.Type.ShouldBeOfType<TButtonTypeRequestPhone>();

        var b2 = l224Row.Buttons[2].ShouldBeOfType<TKeyboardButton>();
        b2.Text.ShouldBe("Share Location");
        b2.Style.ShouldBeNull();
        b2.Type.ShouldBeOfType<TButtonTypeRequestGeoLocation>();

        var b3 = l224Row.Buttons[3].ShouldBeOfType<TKeyboardButton>();
        b3.Text.ShouldBe("Create Quiz");
        b3.Type.ShouldBeOfType<TButtonTypeRequestPoll>().Quiz.ShouldBe(true);

        var b4 = l224Row.Buttons[4].ShouldBeOfType<TKeyboardButton>();
        b4.Text.ShouldBe("Pick User");
        var rp = b4.Type.ShouldBeOfType<TButtonTypeRequestPeer>();
        rp.ButtonId.ShouldBe(7);
        rp.MaxQuantity.ShouldBe(3);
        rp.PeerType.ShouldBeOfType<TRequestPeerTypeUser>().Premium.ShouldBe(true);

        var b5 = l224Row.Buttons[5].ShouldBeOfType<TKeyboardButton>();
        b5.Text.ShouldBe("Open App");
        b5.Type.ShouldBeOfType<TButtonTypeSimpleWebView>().Url.ShouldBe("https://reply-webview.example.org");

        var b6 = l224Row.Buttons[6].ShouldBeOfType<TKeyboardButton>();
        b6.Text.ShouldBe("Input Pick Chat");
        var irp = b6.Type.ShouldBeOfType<TInputButtonTypeRequestPeer>();
        irp.NameRequested.ShouldBeTrue();
        irp.UsernameRequested.ShouldBeTrue();
        irp.PhotoRequested.ShouldBeTrue();
        irp.ButtonId.ShouldBe(8);
        irp.MaxQuantity.ShouldBe(5);
        irp.PeerType.ShouldBeOfType<TRequestPeerTypeChat>().Creator.ShouldBeTrue();

        // Verify L221 row
        var l221Row = markup.Rows[1].ShouldBeOfType<TKeyboardButtonRow>();
        l221Row.Buttons.Count.ShouldBe(7);
        l221Row.Buttons.All(btn => btn is TKeyboardButton { Style: null }).ShouldBeTrue();
        l221Row.Buttons[0].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeDefault>();
        l221Row.Buttons[1].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPhone>();
        l221Row.Buttons[2].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestGeoLocation>();
        l221Row.Buttons[3].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPoll>().Quiz.ShouldBe(false);
        var oldRp = l221Row.Buttons[4].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPeer>();
        oldRp.ButtonId.ShouldBe(11);
        oldRp.MaxQuantity.ShouldBe(2);
        l221Row.Buttons[5].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeSimpleWebView>().Url.ShouldBe("https://old-simple.example.org");
        var oldIrp = l221Row.Buttons[6].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TInputButtonTypeRequestPeer>();
        oldIrp.NameRequested.ShouldBeTrue();
        oldIrp.UsernameRequested.ShouldBeFalse();
        oldIrp.PhotoRequested.ShouldBeFalse();
        oldIrp.ButtonId.ShouldBe(12);

        // Round-trip re-serialize to native L237 and deserialize again
        var roundTripped = markup.ToBytes().ToTObject<TReplyKeyboardMarkup>();
        roundTripped.Rows.Count.ShouldBe(2);
        roundTripped.Rows[0].Buttons[0].ShouldBeOfType<TKeyboardButton>().ConstructorId.ShouldBe(0x2f67a72fu);
        roundTripped.Placeholder.ShouldBe("Type something...");
    }

    // ---------------------------------------------------------------------------------------------
    // 4. All 16 bit-compatible legacy CIDs (L221–L236 -> L237)
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0x9cb490e9u)] // L221-222 TMessage
    [InlineData(0x3ae56482u)] // L223-236 TMessage
    public void LegacyMessage_BothCids_DeserializeWithNestedLegacyReplyHeaderAndInlineMarkup(uint legacyMessageCid)
    {
        // Build raw legacy TMessageReplyHeader#1b97dd66
        var replyHeaderBytes = WithLegacyCid(0x1b97dd66u, new TMessageReplyHeader
        {
            ReplyToMsgId = 77,
            ForumTopic = true,
            Quote = true,
            QuoteText = "quoted excerpt",
            QuoteOffset = 5
        });

        // Build raw legacy TReplyInlineMarkup#48a30254 containing a L224 styled URL button
        var markupWriter = new ArrayBufferWriter<byte>();
        markupWriter.Write(LegacyReplyInlineMarkupCid);
        markupWriter.Write(VectorCid);
        markupWriter.Write(1);
        WriteLegacyRowHeader(markupWriter, 1);
        markupWriter.Write(0xd80c25ecu);
        writerWriteInt(markupWriter, 0);
        markupWriter.Write("Docs");
        markupWriter.Write("https://corefork.telegram.org");

        // Build raw legacy TMessage bytes directly on wire
        var writer = new ArrayBufferWriter<byte>();
        writer.Write(legacyMessageCid);
        // flags: Out(bit1) | ReplyTo(bit3) | ReplyMarkup(bit6) | FromId(bit8)
        var flags = (1 << 1) | (1 << 3) | (1 << 6) | (1 << 8);
        // flags2: PaidMessageStars(bit6) — present in both L221+ and L224+
        var flags2 = 1 << 6;
        writer.Write(flags);
        writer.Write(flags2);
        writer.Write(1001); // Id
        writer.Write(new TPeerUser { UserId = 42L }); // FromId
        writer.Write(new TPeerChannel { ChannelId = 9001L }); // PeerId
        writer.WriteRawBytes(replyHeaderBytes); // ReplyTo (legacy #1b97dd66)
        writer.Write(1730000000); // Date
        writer.Write("Persisted legacy message"); // Message
        writer.WriteRawBytes(markupWriter.WrittenSpan); // ReplyMarkup (legacy #48a30254)
        writer.Write(25L); // PaidMessageStars

        var msg = writer.WrittenSpan.ToArray().ToTObject<IMessage>().ShouldBeOfType<TMessage>();
        msg.Out.ShouldBeTrue();
        msg.Id.ShouldBe(1001);
        msg.FromId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(42L);
        msg.PeerId.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(9001L);
        msg.Date.ShouldBe(1730000000);
        msg.Message.ShouldBe("Persisted legacy message");
        msg.PaidMessageStars.ShouldBe(25L);
        msg.RichMessage.ShouldBeNull();
        msg.GuestchatViaFrom.ShouldBeNull();

        var rh = msg.ReplyTo.ShouldBeOfType<TMessageReplyHeader>();
        rh.ReplyToMsgId.ShouldBe(77);
        rh.ForumTopic.ShouldBeTrue();
        rh.QuoteText.ShouldBe("quoted excerpt");
        rh.QuoteOffset.ShouldBe(5);

        var inline = msg.ReplyMarkup.ShouldBeOfType<TReplyInlineMarkup>();
        inline.Rows.Count.ShouldBe(1);
        inline.Rows[0].Buttons[0].Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://corefork.telegram.org");
    }

    [Fact]
    public void LegacyBitCompatibleEntities_AllRemaining14Cids_DeserializeCleanly()
    {
        // 3. TMessageReplyHeader#1b97dd66
        var replyHeader = WithLegacyCid(0x1b97dd66u, new TMessageReplyHeader
        {
            ReplyToScheduled = true,
            ReplyToMsgId = 555,
            ReplyToPeerId = new TPeerUser { UserId = 10L },
            QuoteText = "hello",
            TodoItemId = 3,
            PollOption = new byte[] { 0x31 }
        }).ToTObject<IMessageReplyHeader>().ShouldBeOfType<TMessageReplyHeader>();
        replyHeader.ReplyToScheduled.ShouldBeTrue();
        replyHeader.ReplyToMsgId.ShouldBe(555);
        replyHeader.QuoteText.ShouldBe("hello");
        replyHeader.TodoItemId.ShouldBe(3);
        replyHeader.PollOption!.Value.ToArray().ShouldBe(new byte[] { 0x31 });

        // 4. TInputReplyToMessage#3bd4b7c2
        var inputReply = WithLegacyCid(0x3bd4b7c2u, new TInputReplyToMessage
        {
            ReplyToMsgId = 888,
            TopMsgId = 10,
            QuoteText = "quoted",
            QuoteOffset = 2,
            TodoItemId = 4,
            PollOption = new byte[] { 0x32 }
        }).ToTObject<IInputReplyTo>().ShouldBeOfType<TInputReplyToMessage>();
        inputReply.ReplyToMsgId.ShouldBe(888);
        inputReply.TopMsgId.ShouldBe(10);
        inputReply.QuoteText.ShouldBe("quoted");
        inputReply.TodoItemId.ShouldBe(4);
        inputReply.QuoteRich.ShouldBeNull();

        // 5. TStarGiftUnique#85f0a9cd (also embedded inside #6 TMessageActionStarGiftUnique#e6c31522!)
        var legacyGiftBytes = WithLegacyCid(0x85f0a9cdu, new TStarGiftUnique
        {
            RequirePremium = true,
            ThemeAvailable = true,
            Id = 7001L,
            GiftId = 8001L,
            Title = "Plush Pepe",
            Slug = "PlushPepe-1",
            Num = 1,
            OwnerId = new TPeerUser { UserId = 42L },
            Attributes = [],
            AvailabilityIssued = 100,
            AvailabilityTotal = 1000,
            OfferMinStars = 500
        });
        var gift = legacyGiftBytes.ToTObject<IStarGift>().ShouldBeOfType<TStarGiftUnique>();
        gift.Id.ShouldBe(7001L);
        gift.Title.ShouldBe("Plush Pepe");
        gift.Slug.ShouldBe("PlushPepe-1");
        gift.OfferMinStars.ShouldBe(500);
        gift.OnchainSale.ShouldBeFalse();

        // 6. TMessageActionStarGiftUnique#e6c31522 (with nested legacy TStarGiftUnique#85f0a9cd)
        var actionWriter = new ArrayBufferWriter<byte>();
        actionWriter.Write(0xe6c31522u);
        actionWriter.Write((1 << 0) | (1 << 2) | (1 << 4) | (1 << 7)); // Upgrade | Saved | TransferStars | Peer+SavedId
        actionWriter.WriteRawBytes(legacyGiftBytes);
        actionWriter.Write(250L); // TransferStars
        actionWriter.Write(new TPeerUser { UserId = 99L }); // Peer
        actionWriter.Write(123456L); // SavedId
        var giftAction = actionWriter.WrittenSpan.ToArray().ToTObject<IMessageAction>().ShouldBeOfType<TMessageActionStarGiftUnique>();
        giftAction.Upgrade.ShouldBeTrue();
        giftAction.Saved.ShouldBeTrue();
        giftAction.TransferStars.ShouldBe(250L);
        giftAction.Peer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(99L);
        giftAction.SavedId.ShouldBe(123456L);
        giftAction.Gift.ShouldBeOfType<TStarGiftUnique>().Slug.ShouldBe("PlushPepe-1");
        giftAction.Message.ShouldBeNull();

        // 7. TDraftMessage#96eaa5eb
        var draft = WithLegacyCid(0x96eaa5ebu, new TDraftMessage
        {
            NoWebpage = true,
            InvertMedia = true,
            Message = "unfinished draft",
            Date = 1730000100,
            Effect = 5104841245755180586L
        }).ToTObject<IDraftMessage>().ShouldBeOfType<TDraftMessage>();
        draft.NoWebpage.ShouldBeTrue();
        draft.InvertMedia.ShouldBeTrue();
        draft.Message.ShouldBe("unfinished draft");
        draft.Date.ShouldBe(1730000100);
        draft.Effect.ShouldBe(5104841245755180586L);
        draft.AiStyle.ShouldBeNull();

        // 8. TDraftMessageEmpty#1b0c841a
        var draftEmpty = WithLegacyCid(0x1b0c841au, new TDraftMessageEmpty
        {
            Date = 1730000200
        }).ToTObject<IDraftMessage>().ShouldBeOfType<TDraftMessageEmpty>();
        draftEmpty.Date.ShouldBe(1730000200);
        draftEmpty.AiStyle.ShouldBeNull();

        // 9. TPoll#b8425be9 (written by hand matching L224 layout including Hash)
        var pollWriter = new ArrayBufferWriter<byte>();
        pollWriter.Write(0xb8425be9u);
        pollWriter.Write(999000111L); // Id
        pollWriter.Write((1 << 1) | (1 << 3) | (1 << 4)); // PublicVoters | Quiz | ClosePeriod
        pollWriter.Write(new TTextWithEntities { Text = "Best layer?", Entities = [] });
        pollWriter.Write(new TVector<IPollAnswer>
        {
            new TPollAnswer { Text = new TTextWithEntities { Text = "237", Entities = [] }, Option = "1" }
        });
        pollWriter.Write(60); // ClosePeriod
        pollWriter.Write(0x1122334455667788L); // Hash
        var poll = pollWriter.WrittenSpan.ToArray().ToTObject<IPoll>().ShouldBeOfType<TPoll>();
        poll.Id.ShouldBe(999000111L);
        poll.PublicVoters.ShouldBeTrue();
        poll.Quiz.ShouldBeTrue();
        poll.Question.Text.ShouldBe("Best layer?");
        poll.Answers.Count.ShouldBe(1);
        poll.ClosePeriod.ShouldBe(60);
        poll.CountriesIso2.ShouldBeNull();
        poll.Hash.ShouldBe(0x1122334455667788L);

        // 10. TChannel#1c32b11c
        var channel = WithLegacyCid(0x1c32b11cu, new TChannel
        {
            Creator = true,
            Broadcast = true,
            Id = 100200300L,
            AccessHash = 999888777L,
            Title = "Legacy Channel",
            Username = "legacy_ch",
            Photo = new TChatPhotoEmpty(),
            Date = 1730000300,
            ParticipantsCount = 42,
            SendPaidMessagesStars = 10L
        }).ToTObject<IChat>().ShouldBeOfType<TChannel>();
        channel.Id.ShouldBe(100200300L);
        channel.Title.ShouldBe("Legacy Channel");
        channel.Username.ShouldBe("legacy_ch");
        channel.ParticipantsCount.ShouldBe(42);
        channel.SendPaidMessagesStars.ShouldBe(10L);
        channel.LinkedCommunityId.ShouldBeNull();

        // 11. TChannelFull#e4e0b29d
        var channelFull = WithLegacyCid(0xe4e0b29du, new TChannelFull
        {
            CanViewParticipants = true,
            Id = 100200300L,
            About = "Channel bio",
            ParticipantsCount = 42,
            ReadInboxMaxId = 10,
            ReadOutboxMaxId = 10,
            UnreadCount = 0,
            ChatPhoto = new TPhotoEmpty { Id = 0 },
            NotifySettings = new TPeerNotifySettings(),
            BotInfo = [],
            Pts = 15,
            SendPaidMessagesStars = 5L
        }).ToTObject<IChatFull>().ShouldBeOfType<TChannelFull>();
        channelFull.Id.ShouldBe(100200300L);
        channelFull.About.ShouldBe("Channel bio");
        channelFull.Pts.ShouldBe(15);
        channelFull.GuardBotId.ShouldBeNull();

        // 12. TUser#31774388
        var user = WithLegacyCid(0x31774388u, new TUser
        {
            Self = true,
            Verified = true,
            Id = 12345L,
            AccessHash = 54321L,
            FirstName = "Alice",
            LastName = "Smith",
            Username = "alice",
            Phone = "1234567890",
            SendPaidMessagesStars = 15L
        }).ToTObject<IUser>().ShouldBeOfType<TUser>();
        user.Self.ShouldBeTrue();
        user.Verified.ShouldBeTrue();
        user.Id.ShouldBe(12345L);
        user.FirstName.ShouldBe("Alice");
        user.Username.ShouldBe("alice");
        user.LinkedCommunityId.ShouldBeNull();

        // 13. TPeerSettings#f47741f7
        var peerSettings = WithLegacyCid(0xf47741f7u, new TPeerSettings
        {
            AddContact = true,
            BlockContact = true,
            GeoDistance = 250,
            ChargePaidMessageStars = 50L,
            RegistrationMonth = "05.2024",
            PhoneCountry = "US"
        }).ToTObject<IPeerSettings>().ShouldBeOfType<TPeerSettings>();
        peerSettings.AddContact.ShouldBeTrue();
        peerSettings.GeoDistance.ShouldBe(250);
        peerSettings.ChargePaidMessageStars.ShouldBe(50L);
        peerSettings.RegistrationMonth.ShouldBe("05.2024");
        peerSettings.BotOwnerId.ShouldBeNull();

        // 14. TUserFull#06cbe645
        var userFull = WithLegacyCid(0x06cbe645u, new TUserFull
        {
            CanPinMessage = true,
            Id = 12345L,
            About = "Hello bio",
            Settings = new TPeerSettings { AddContact = true },
            NotifySettings = new TPeerNotifySettings(),
            CommonChatsCount = 3,
            BotManagerId = 77777L
        }).ToTObject<IUserFull>().ShouldBeOfType<TUserFull>();
        userFull.Id.ShouldBe(12345L);
        userFull.About.ShouldBe("Hello bio");
        userFull.CommonChatsCount.ShouldBe(3);
        userFull.BotManagerId.ShouldBe(77777L);
        userFull.WalletCard.ShouldBeNull();

        // 15. TConnectedBot#cd64636c
        var connectedBot = WithLegacyCid(0xcd64636cu, new TConnectedBot
        {
            BotId = 900900L,
            Recipients = new TBusinessBotRecipients { ExistingChats = true, NewChats = true },
            Rights = new TBusinessBotRights { Reply = true, ReadMessages = true }
        }).ToTObject<IConnectedBot>().ShouldBeOfType<TConnectedBot>();
        connectedBot.BotId.ShouldBe(900900L);
        connectedBot.Recipients.ShouldBeOfType<TBusinessBotRecipients>().ExistingChats.ShouldBeTrue();
        connectedBot.Rights.ShouldBeOfType<TBusinessBotRights>().Reply.ShouldBeTrue();
        connectedBot.Device.ShouldBeNull();

        // 16. TUpdateChannelTooLong#108d941f
        var tooLongWriter = new ArrayBufferWriter<byte>();
        tooLongWriter.Write(0x108d941fu);
        tooLongWriter.Write(1 << 0); // Pts bit0
        tooLongWriter.Write(555000111L); // ChannelId
        tooLongWriter.Write(777); // Pts
        var tooLong = tooLongWriter.WrittenSpan.ToArray().ToTObject<IUpdate>().ShouldBeOfType<TUpdateChannelTooLong>();
        tooLong.ChannelId.ShouldBe(555000111L);
        tooLong.Pts.ShouldBe(777);
        tooLong.LastMsgId.ShouldBeNull();
        tooLong.LastMsgDate.ShouldBeNull();
    }

    // ---------------------------------------------------------------------------------------------
    // 5. All 4 non-bit-compatible L224 entities (BotVerification, BotVerifierSettings, BotCommand,
    //    UpdateBotChatInviteRequester)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void LegacyBotVerification_F93cd45c_UpgradesStringDescriptionToTextWithEntities()
    {
        var writer = new ArrayBufferWriter<byte>();
        writer.Write(0xf93cd45cu);
        writer.Write(420001L); // BotId
        writer.Write(5368324170671202286L); // Icon
        writer.Write("Verified official partner"); // L224 plain string description

        var verification = writer.WrittenSpan.ToArray().ToTObject<IBotVerification>().ShouldBeOfType<TBotVerification>();
        verification.ConstructorId.ShouldBe(0xf72e0ed9u);
        verification.BotId.ShouldBe(420001L);
        verification.Icon.ShouldBe(5368324170671202286L);
        verification.Description.ShouldBeOfType<TTextWithEntities>();
        verification.Description.Text.ShouldBe("Verified official partner");
        verification.Description.Entities.ShouldBeEmpty();

        // Native L237 re-serialization round-trip
        var rt = verification.ToBytes().ToTObject<IBotVerification>().ShouldBeOfType<TBotVerification>();
        rt.Description.Text.ShouldBe("Verified official partner");
    }

    [Theory]
    [InlineData(true, "Default custom verification text")]
    [InlineData(false, null)]
    public void LegacyBotVerifierSettings_B0cd6617_UpgradesOptionalStringToTextWithEntities(
        bool canModify,
        string? customDescription)
    {
        var writer = new ArrayBufferWriter<byte>();
        writer.Write(0xb0cd6617u);
        var flags = 0;
        if (customDescription != null) flags |= 1 << 0;
        if (canModify) flags |= 1 << 1;
        writer.Write(flags);
        writer.Write(777888999L); // Icon
        writer.Write("Acme Corp"); // Company
        if (customDescription != null)
        {
            writer.Write(customDescription);
        }

        var settings = writer.WrittenSpan.ToArray().ToTObject<IBotVerifierSettings>().ShouldBeOfType<TBotVerifierSettings>();
        settings.ConstructorId.ShouldBe(0xa12aefffu);
        settings.CanModifyCustomDescription.ShouldBe(canModify);
        settings.Icon.ShouldBe(777888999L);
        settings.Company.ShouldBe("Acme Corp");

        if (customDescription != null)
        {
            settings.CustomDescription.ShouldNotBeNull();
            settings.CustomDescription!.Text.ShouldBe(customDescription);
            settings.CustomDescription.Entities.ShouldBeEmpty();
        }
        else
        {
            settings.CustomDescription.ShouldBeNull();
        }

        var rt = settings.ToBytes().ToTObject<IBotVerifierSettings>().ShouldBeOfType<TBotVerifierSettings>();
        rt.Company.ShouldBe("Acme Corp");
        rt.CanModifyCustomDescription.ShouldBe(canModify);
        rt.CustomDescription?.Text.ShouldBe(customDescription);
    }

    [Fact]
    public void LegacyBotCommand_C27ac8c7_DeserializesWithoutFlagsToNativeL237()
    {
        var writer = new ArrayBufferWriter<byte>();
        writer.Write(0xc27ac8c7u);
        writer.Write("start");
        writer.Write("Start the bot");

        var cmd = writer.WrittenSpan.ToArray().ToTObject<IBotCommand>().ShouldBeOfType<TBotCommand>();
        cmd.ConstructorId.ShouldBe(0x9852d6d2u);
        cmd.Ephemeral.ShouldBeFalse();
        cmd.Command.ShouldBe("start");
        cmd.Description.ShouldBe("Start the bot");

        var rt = cmd.ToBytes().ToTObject<IBotCommand>().ShouldBeOfType<TBotCommand>();
        rt.Command.ShouldBe("start");
        rt.Description.ShouldBe("Start the bot");
    }

    [Fact]
    public void LegacyUpdateBotChatInviteRequester_11dfa986_DeserializesWithoutFlagsToNativeL237()
    {
        var invite = new TChatInviteExported
        {
            Link = "https://t.me/+legacyInvite",
            AdminId = 100L,
            Date = 1730000000,
            RequestNeeded = true
        };

        var writer = new ArrayBufferWriter<byte>();
        writer.Write(0x11dfa986u);
        writer.Write(new TPeerChannel { ChannelId = 444555L });
        writer.Write(1730000500);
        writer.Write(222333L);
        writer.Write("Requester bio");
        writer.Write(invite);
        writer.Write(88);

        var update = writer.WrittenSpan.ToArray().ToTObject<IUpdate>().ShouldBeOfType<TUpdateBotChatInviteRequester>();
        update.ConstructorId.ShouldBe(0x7cb34d79u);
        update.Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(444555L);
        update.Date.ShouldBe(1730000500);
        update.UserId.ShouldBe(222333L);
        update.About.ShouldBe("Requester bio");
        update.Invite.ShouldBeOfType<TChatInviteExported>().Link.ShouldBe("https://t.me/+legacyInvite");
        update.Qts.ShouldBe(88);
        update.QueryId.ShouldBeNull();

        var rt = update.ToBytes().ToTObject<IUpdate>().ShouldBeOfType<TUpdateBotChatInviteRequester>();
        rt.UserId.ShouldBe(222333L);
        rt.Qts.ShouldBe(88);
    }

    // ---------------------------------------------------------------------------------------------
    // 10. LegacyReplyMarkupJsonConverter + AddLegacyReplyMarkupCompat (persisted EventFlow JSON)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void LegacyReplyMarkupJsonConverter_UpgradesLegacyInlineMarkupAndButtons_AndRoundTrips()
    {
        var options = new JsonSerializerOptions().AddLegacyReplyMarkupCompat();

        const string legacyJson = """
        {
          "$type": "TReplyInlineMarkup",
          "Rows": [
            {
              "$type": "TKeyboardButtonRow",
              "Buttons": [
                {
                  "$type": "TKeyboardButtonCallback",
                  "RequiresPassword": true,
                  "Style": { "$type": "TKeyboardButtonStyle", "BgPrimary": true, "Icon": 5368324170671202286 },
                  "Text": "Select Bot",
                  "Data": "bot_select:cand_bot"
                },
                {
                  "$type": "TKeyboardButtonUrl",
                  "Style": { "$type": "TKeyboardButtonStyle", "BgSuccess": true },
                  "Text": "Docs",
                  "Url": "https://example.org/docs"
                },
                {
                  "$type": "TKeyboardButtonBuy",
                  "Text": "Pay 100"
                },
                {
                  "$type": "TKeyboardButtonGame",
                  "Text": "Play"
                },
                {
                  "$type": "TKeyboardButtonWebView",
                  "Text": "Open App",
                  "Url": "https://app.example.org"
                },
                {
                  "$type": "TKeyboardButtonCopy",
                  "Text": "Copy Token",
                  "CopyText": "tok_12345"
                }
              ]
            },
            {
              "$type": "TKeyboardButtonRow",
              "Buttons": [
                {
                  "$type": "TKeyboardButtonSwitchInline",
                  "SamePeer": true,
                  "Text": "Search Inline",
                  "Query": "cats",
                  "PeerTypes": [
                    { "$type": "TInlineQueryPeerTypePM" },
                    { "$type": "TInlineQueryPeerTypeBroadcast" }
                  ]
                },
                {
                  "$type": "TKeyboardButtonUrlAuth",
                  "Text": "Login",
                  "FwdText": "Forwarded Login",
                  "Url": "https://auth.example.org",
                  "ButtonId": 91
                },
                {
                  "$type": "TInputKeyboardButtonUrlAuth",
                  "RequestWriteAccess": true,
                  "Text": "Input Login",
                  "FwdText": "Input Fwd",
                  "Url": "https://auth.example.org/in",
                  "Bot": { "$type": "TInputUser", "UserId": 777000, "AccessHash": 1234567890 }
                },
                {
                  "$type": "TKeyboardButtonUserProfile",
                  "Text": "View Profile",
                  "UserId": 555001
                },
                {
                  "$type": "TInputKeyboardButtonUserProfile",
                  "Text": "View Input Profile",
                  "UserId": { "$type": "TInputUser", "UserId": 555002, "AccessHash": 9876543210 }
                }
              ]
            }
          ]
        }
        """;

        var markup = JsonSerializer.Deserialize<IReplyMarkup>(legacyJson, options)
            .ShouldBeOfType<TReplyInlineMarkup>();
        markup.Rows.Count.ShouldBe(2);

        var row0 = markup.Rows[0].ShouldBeOfType<TKeyboardInlineButtonRow>().Buttons;
        row0.Count.ShouldBe(6);

        var cbBtn = row0[0].ShouldBeOfType<TKeyboardInlineButton>();
        cbBtn.Text.ShouldBe("Select Bot");
        AssertStyle(cbBtn.Style, bgPrimary: true, bgDanger: false, bgSuccess: false, icon: 5368324170671202286L);
        var cbType = cbBtn.Type.ShouldBeOfType<TInlineButtonTypeCallback>();
        cbType.RequiresPassword.ShouldBeTrue();
        Encoding.UTF8.GetString(cbType.Data.Span).ShouldBe("bot_select:cand_bot");

        var urlBtn = row0[1].ShouldBeOfType<TKeyboardInlineButton>();
        AssertStyle(urlBtn.Style, bgPrimary: false, bgDanger: false, bgSuccess: true, icon: null);
        urlBtn.Type.ShouldBeOfType<TInlineButtonTypeUrl>().Url.ShouldBe("https://example.org/docs");

        row0[2].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeBuy>();
        row0[3].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeGame>();
        row0[4].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeWebView>()
            .Url.ShouldBe("https://app.example.org");
        row0[5].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeCopy>()
            .CopyText.ShouldBe("tok_12345");

        var row1 = markup.Rows[1].ShouldBeOfType<TKeyboardInlineButtonRow>().Buttons;
        row1.Count.ShouldBe(5);

        var swType = row1[0].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeSwitchInline>();
        swType.SamePeer.ShouldBeTrue();
        swType.Query.ShouldBe("cats");
        swType.PeerTypes!.Count.ShouldBe(2);

        var urlAuthType = row1[1].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeUrlAuth>();
        urlAuthType.FwdText.ShouldBe("Forwarded Login");
        urlAuthType.Url.ShouldBe("https://auth.example.org");
        urlAuthType.ButtonId.ShouldBe(91);

        var inputUrlAuth = row1[2].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInputInlineButtonTypeUrlAuth>();
        inputUrlAuth.RequestWriteAccess.ShouldBeTrue();
        inputUrlAuth.Bot.ShouldBeOfType<TInputUser>().UserId.ShouldBe(777000);

        row1[3].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInlineButtonTypeUserProfile>()
            .UserId.ShouldBe(555001);
        row1[4].ShouldBeOfType<TKeyboardInlineButton>().Type.ShouldBeOfType<TInputInlineButtonTypeUserProfile>()
            .UserId.ShouldBeOfType<TInputUser>().UserId.ShouldBe(555002);

        // Native Layer 237 TL serialization + JSON round-trip must preserve exact wire bytes.
        var wireBytes = markup.ToBytes();
        var nativeJson = JsonSerializer.Serialize<IReplyMarkup>(markup, options);
        nativeJson.ShouldContain("TKeyboardInlineButtonRow");
        nativeJson.ShouldContain("TInlineButtonTypeCallback");
        var roundTripped = JsonSerializer.Deserialize<IReplyMarkup>(nativeJson, options)
            .ShouldBeOfType<TReplyInlineMarkup>();
        roundTripped.ToBytes().ShouldBe(wireBytes);
    }

    [Fact]
    public void LegacyReplyMarkupJsonConverter_UpgradesLegacyKeyboardMarkupAndHideAndForceReply_AndRoundTrips()
    {
        var options = new JsonSerializerOptions().AddLegacyReplyMarkupCompat();

        const string legacyKbJson = """
        {
          "$type": "TReplyKeyboardMarkup",
          "Resize": true,
          "Persistent": true,
          "Placeholder": "Pick one",
          "Rows": [
            {
              "$type": "TKeyboardButtonRow",
              "Buttons": [
                { "$type": "TKeyboardButton", "Text": "Plain Option" },
                { "$type": "TKeyboardButtonRequestPhone", "Text": "Share Phone" },
                { "$type": "TKeyboardButtonRequestGeoLocation", "Text": "Share Geo" },
                { "$type": "TKeyboardButtonRequestPoll", "Text": "Quiz", "Quiz": true },
                {
                  "$type": "TKeyboardButtonRequestPeer",
                  "Text": "Pick User",
                  "ButtonId": 7,
                  "MaxQuantity": 3,
                  "PeerType": { "$type": "TRequestPeerTypeUser", "Bot": true }
                },
                {
                  "$type": "TInputKeyboardButtonRequestPeer",
                  "Text": "Pick Input Peer",
                  "NameRequested": true,
                  "UsernameRequested": true,
                  "PhotoRequested": true,
                  "ButtonId": 8,
                  "MaxQuantity": 2,
                  "PeerType": { "$type": "TRequestPeerTypeUser" }
                },
                { "$type": "TKeyboardButtonSimpleWebView", "Text": "Mini App", "Url": "https://mini.example.org" }
              ]
            }
          ]
        }
        """;

        var kb = JsonSerializer.Deserialize<IReplyMarkup>(legacyKbJson, options)
            .ShouldBeOfType<TReplyKeyboardMarkup>();
        kb.Resize.ShouldBeTrue();
        kb.Persistent.ShouldBeTrue();
        kb.Placeholder.ShouldBe("Pick one");

        var buttons = kb.Rows[0].ShouldBeOfType<TKeyboardButtonRow>().Buttons;
        buttons.Count.ShouldBe(7);
        buttons[0].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeDefault>();
        buttons[1].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPhone>();
        buttons[2].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestGeoLocation>();
        buttons[3].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPoll>().Quiz.ShouldBe(true);

        var reqPeer = buttons[4].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeRequestPeer>();
        reqPeer.ButtonId.ShouldBe(7);
        reqPeer.MaxQuantity.ShouldBe(3);
        reqPeer.PeerType.ShouldBeOfType<TRequestPeerTypeUser>().Bot.ShouldBe(true);

        var inputReqPeer = buttons[5].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TInputButtonTypeRequestPeer>();
        inputReqPeer.NameRequested.ShouldBeTrue();
        inputReqPeer.UsernameRequested.ShouldBeTrue();
        inputReqPeer.PhotoRequested.ShouldBeTrue();
        inputReqPeer.ButtonId.ShouldBe(8);
        inputReqPeer.MaxQuantity.ShouldBe(2);

        buttons[6].ShouldBeOfType<TKeyboardButton>().Type.ShouldBeOfType<TButtonTypeSimpleWebView>()
            .Url.ShouldBe("https://mini.example.org");

        var kbWire = kb.ToBytes();
        var kbRt = JsonSerializer.Deserialize<IReplyMarkup>(
            JsonSerializer.Serialize<IReplyMarkup>(kb, options), options).ShouldBeOfType<TReplyKeyboardMarkup>();
        kbRt.ToBytes().ShouldBe(kbWire);

        // Hide & ForceReply round-trip
        var hide = JsonSerializer.Deserialize<IReplyMarkup>("""{"$type":"TReplyKeyboardHide","Selective":true}""", options)
            .ShouldBeOfType<TReplyKeyboardHide>();
        hide.Selective.ShouldBeTrue();
        JsonSerializer.Deserialize<IReplyMarkup>(JsonSerializer.Serialize<IReplyMarkup>(hide, options), options)
            .ShouldBeOfType<TReplyKeyboardHide>().Selective.ShouldBeTrue();

        var forceReply = JsonSerializer.Deserialize<IReplyMarkup>(
                """{"$type":"TReplyKeyboardForceReply","SingleUse":true,"Selective":true,"Placeholder":"Reply here"}""", options)
            .ShouldBeOfType<TReplyKeyboardForceReply>();
        forceReply.SingleUse.ShouldBeTrue();
        forceReply.Selective.ShouldBeTrue();
        forceReply.Placeholder.ShouldBe("Reply here");
        JsonSerializer.Deserialize<IReplyMarkup>(JsonSerializer.Serialize<IReplyMarkup>(forceReply, options), options)
            .ShouldBeOfType<TReplyKeyboardForceReply>().Placeholder.ShouldBe("Reply here");
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private static void WriteLegacyRowHeader(ArrayBufferWriter<byte> writer, int buttonCount)
    {
        writer.Write(KeyboardButtonRowCid);
        writer.Write(VectorCid);
        writer.Write(buttonCount);
    }

    private static void writerWriteInt(ArrayBufferWriter<byte> writer, int value) => writer.Write(value);

    private static byte[] WithLegacyCid<T>(uint legacyCid, T obj) where T : IObject
    {
        var bytes = obj.ToBytes();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), legacyCid);
        return bytes;
    }

    private static void AssertStyle(
        IKeyboardButtonStyle? style,
        bool bgPrimary,
        bool bgDanger,
        bool bgSuccess,
        long? icon)
    {
        var s = style.ShouldBeOfType<TKeyboardButtonStyle>();
        s.BgPrimary.ShouldBe(bgPrimary);
        s.BgDanger.ShouldBe(bgDanger);
        s.BgSuccess.ShouldBe(bgSuccess);
        s.Icon.ShouldBe(icon);
    }
}
