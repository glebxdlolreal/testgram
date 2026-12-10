using System.Buffers;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Messages;

namespace MyTelegram.LayerTranscoding.Tests;

public sealed class PrimitiveBoxedCoercionTests
{
    private static readonly TlLayerRegistry Registry = new();
    private static readonly Id32Mapper Id32 = new();
    private static readonly SemanticRuleEngine Rules = new();
    private static readonly LayerTranscoder Transcoder = new(Registry, Id32, Rules);

    [Fact]
    public void LegacyChannelsGetMessages_93d7b347_CoercesVectorIntToInputMessageId()
    {
        // Layer 71 defines: channels.getMessages#93d7b347 channel:InputChannel id:Vector<int> = messages.Messages;
        // Canonical Layer 237 defines: channels.getMessages#ad8c9a23 channel:InputChannel id:Vector<InputMessage> = messages.Messages;
        var legacySchema = Registry.GetSchema(71);
        legacySchema.TryGetById(0x93d7b347u, out var legacyFn).ShouldBeTrue();
        legacyFn!.Name.ShouldBe("channels.getMessages");
        legacySchema.TryGetType("inputChannel", out var inputChannelDef).ShouldBeTrue();

        var legacyChannel = new TlObject(
            inputChannelDef!,
            new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["channel_id"] = new TlInt(12345),
                ["access_hash"] = new TlLong(987654321L)
            });

        var legacyRequest = new TlObject(
            legacyFn,
            new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["channel"] = legacyChannel,
                ["id"] = new TlVector([new TlInt(0x2a99), new TlInt(42)], "int")
            });

        var writer = new TlBinaryWriter();
        writer.WriteObject(legacyRequest);
        var legacyBytes = writer.ToArray();

        var transcoded = Transcoder.TranscodeRequestToCanonical(legacyBytes, 71);
        transcoded.ShouldNotBeNull();
        transcoded.CanonicalMethodName.ShouldBe("channels.getMessages");

        // Must deserialize cleanly as canonical Layer 237 RequestGetMessages without 0x2a99 unknown-constructor crash
        ReadOnlyMemory<byte> canonicalMem = transcoded.CanonicalBytes!;
        var canonicalRequest = canonicalMem.Read<MyTelegram.Schema.Channels.RequestGetMessages>();

        canonicalRequest.Id.Count.ShouldBe(2);
        var first = canonicalRequest.Id[0].ShouldBeOfType<TInputMessageID>();
        var second = canonicalRequest.Id[1].ShouldBeOfType<TInputMessageID>();
        first.Id.ShouldBe(0x2a99);
        second.Id.ShouldBe(42);
    }

    [Fact]
    public void LegacyMessagesGetMessages_4222fa74_CoercesVectorIntToInputMessageId()
    {
        // Layer 71 defines: messages.getMessages#4222fa74 id:Vector<int> = messages.Messages;
        var legacySchema = Registry.GetSchema(71);
        legacySchema.TryGetById(0x4222fa74u, out var legacyFn).ShouldBeTrue();
        legacyFn!.Name.ShouldBe("messages.getMessages");

        var legacyRequest = new TlObject(
            legacyFn,
            new Dictionary<string, TlValue>(StringComparer.Ordinal)
            {
                ["id"] = new TlVector([new TlInt(101), new TlInt(202)], "int")
            });

        var writer = new TlBinaryWriter();
        writer.WriteObject(legacyRequest);

        var transcoded = Transcoder.TranscodeRequestToCanonical(writer.ToArray(), 71);
        transcoded.ShouldNotBeNull();
        transcoded.CanonicalMethodName.ShouldBe("messages.getMessages");

        ReadOnlyMemory<byte> canonicalMem = transcoded.CanonicalBytes!;
        var canonicalRequest = canonicalMem.Read<MyTelegram.Schema.Messages.RequestGetMessages>();

        canonicalRequest.Id.Count.ShouldBe(2);
        canonicalRequest.Id[0].ShouldBeOfType<TInputMessageID>().Id.ShouldBe(101);
        canonicalRequest.Id[1].ShouldBeOfType<TInputMessageID>().Id.ShouldBe(202);
    }

    [Fact]
    public void TranscodeValue_CoercesPrimitivesToBoxedCanonicalTypes()
    {
        var srcSchema = Registry.GetSchema(133);
        var dstSchema = Registry.CanonicalServerSchema;

        // int -> InputMessage
        var im = Transcoder.TranscodeValue(new TlInt(777), srcSchema, dstSchema, "InputMessage", false, false, "test", "id")
            .ShouldBeOfType<TlObject>();
        im.Definition.Name.ShouldBe("inputMessageID");
        ((TlInt)im.Fields["id"]).Value.ShouldBe(777);

        // int -> PeerColor
        var pc = Transcoder.TranscodeValue(new TlInt(3), srcSchema, dstSchema, "PeerColor", false, false, "test", "color")
            .ShouldBeOfType<TlObject>();
        pc.Definition.Name.ShouldBe("peerColor");
        ((TlInt)pc.Fields["color"]).Value.ShouldBe(3);

        // string -> Reaction (non-empty and empty)
        var re = Transcoder.TranscodeValue(new TlString("🔥"), srcSchema, dstSchema, "Reaction", false, false, "test", "reaction")
            .ShouldBeOfType<TlObject>();
        re.Definition.Name.ShouldBe("reactionEmoji");
        ((TlString)re.Fields["emoticon"]).Value.ShouldBe("🔥");

        var reEmpty = Transcoder.TranscodeValue(new TlString(string.Empty), srcSchema, dstSchema, "Reaction", false, false, "test", "reaction")
            .ShouldBeOfType<TlObject>();
        reEmpty.Definition.Name.ShouldBe("reactionEmpty");

        // Bool -> PaidReactionPrivacy
        var anon = Transcoder.TranscodeValue(TlBool.True, srcSchema, dstSchema, "PaidReactionPrivacy", false, false, "test", "private")
            .ShouldBeOfType<TlObject>();
        anon.Definition.Name.ShouldBe("paidReactionPrivacyAnonymous");

        var def = Transcoder.TranscodeValue(TlBool.False, srcSchema, dstSchema, "PaidReactionPrivacy", false, false, "test", "private")
            .ShouldBeOfType<TlObject>();
        def.Definition.Name.ShouldBe("paidReactionPrivacyDefault");

        // long -> InputPeer
        var ip = Transcoder.TranscodeValue(new TlLong(2_000_005L), srcSchema, dstSchema, "InputPeer", false, false, "test", "peer")
            .ShouldBeOfType<TlObject>();
        ip.Definition.Name.ShouldBe("inputPeerUser");
        ((TlLong)ip.Fields["user_id"]).Value.ShouldBe(2_000_005L);
        ((TlLong)ip.Fields["access_hash"]).Value.ShouldBe(0L);
    }
}
