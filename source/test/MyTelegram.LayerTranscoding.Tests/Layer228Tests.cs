using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Messages;

namespace MyTelegram.LayerTranscoding.Tests;

public sealed class Layer228Tests
{
    private static readonly TlLayerRegistry Registry = new();
    private static readonly LayerTranscoder Transcoder = new(Registry, new Id32Mapper(), new SemanticRuleEngine());

    [Fact]
    public void Final_layer_228_schema_contains_its_new_api_and_not_preview_or_layer_229_fields()
    {
        var schema = Registry.GetSchema(228);
        schema.Layer.ShouldBe(228);

        foreach (var method in new[]
        {
            "messages.translateRichMessage",
            "messages.composeRichMessageWithAI",
            "messages.requestChatJoinWebView",
            "communities.create",
            "communities.togglePeerLink",
            "communities.getJoinedCommunities",
            "communities.toggleCommunityCollapsedInDialogs",
            "communities.getPeerLinkRequests",
            "communities.togglePeerLinkRequestApproval",
            "communities.toggleAllPeerLinkRequestApproval",
            "communities.toggleParticipantBanned",
            "communities.getParticipantJoinedChats",
            "ephemeral.sendMessage",
            "ephemeral.deleteMessage",
            "ephemeral.reportMessage",
            "ephemeral.getCallbackAnswer"
        })
        {
            schema.FunctionsByName.ShouldContainKey(method);
        }

        schema.FunctionsByName["messages.sendMessage"].ParamsByName.ShouldNotContainKey("ephemeral_receiver_bot_id");
        schema.FunctionsByName["ephemeral.editMessage"].ConstructorId.ShouldBe(0x13f250eeu);
        schema.FunctionsByName["auth.cancelWebTokenAuthorization"].ConstructorId.ShouldBe(0x490dada1u);
        schema.TypesByName["updateEphemeralBotCallbackQuery"].ConstructorId.ShouldBe(0x9b380762u);
        schema.ById.ShouldNotContainKey(0x5b1ccb28u);
        schema.ById[0x61ca29d3].Name.ShouldBe("messages.chatInviteJoinResultWebView");
        schema.ById[0x61ca29d3].ParamsByName.Keys.ShouldBe(["bot_id", "query_id", "users"]);
    }

    [Fact]
    public void Layer_228_search_global_community_flag_reaches_the_canonical_request()
    {
        var request = new RequestSearchGlobal
        {
            Community = new TInputChannel { ChannelId = 9001, AccessHash = 9002 },
            Q = "community search",
            Filter = new TInputMessagesFilterEmpty(),
            OffsetPeer = new TInputPeerEmpty(),
            Limit = 20
        };

        var result = Transcoder.TranscodeRequestToCanonical(request.ToBytes(), 228);

        result.Success.ShouldBeTrue();
        result.CanonicalMethodName.ShouldBe("messages.searchGlobal");
        var decoded = result.CanonicalBytes!.ToTObject<RequestSearchGlobal>()!;
        decoded.Community.ShouldBeOfType<TInputChannel>().ChannelId.ShouldBe(9001);
        decoded.Community.ShouldBeOfType<TInputChannel>().AccessHash.ShouldBe(9002);
    }

    [Fact]
    public void Layer_228_community_peer_flag_reaches_the_canonical_request()
    {
        var request = new RequestGetAdminedPublicChannels { ForCommunityPeer = true };

        var result = Transcoder.TranscodeRequestToCanonical(request.ToBytes(), 228);

        result.Success.ShouldBeTrue();
        result.CanonicalMethodName.ShouldBe("channels.getAdminedPublicChannels");
        result.CanonicalBytes!.ToTObject<RequestGetAdminedPublicChannels>()!.ForCommunityPeer.ShouldBeTrue();
    }

    [Fact]
    public void Final_edit_and_bot_callback_round_trip_the_228_peer_and_content()
    {
        var writer = new TlBinaryWriter();
        writer.WriteUInt32(0x13f250ee);
        writer.WriteInt32(1);
        writer.WriteRawBytes(new TInputPeerChannel { ChannelId = 91, AccessHash = 77 }.ToBytes());
        writer.WriteRawBytes(new TInputUser { UserId = 42, AccessHash = 88 }.ToBytes());
        writer.WriteInt32(15);
        writer.WriteString("edited");
        var result = Transcoder.TranscodeRequestToCanonical(writer.ToArray(), 228);
        result.Success.ShouldBeTrue();
        var edit = result.CanonicalBytes!.ToTObject<MyTelegram.Schema.Ephemeral.RequestEditMessage>()!;
        edit.Peer.ShouldBeOfType<TInputPeerChannel>().ChannelId.ShouldBe(91);
        edit.Message.ShouldBe("edited");
        edit.ReceiverId.ShouldBeOfType<TInputUser>().UserId.ShouldBe(42);
        var callback = new TUpdateEphemeralBotCallbackQuery
        {
            QueryId = 22, UserId = 42, Peer = new TPeerChannel { ChannelId = 91 }, MsgId = edit.Id,
            Data = new byte[] { 3 }, Message = new TEphemeralMessage
            {
                Id = edit.Id, PeerId = new TPeerChannel { ChannelId = 91 }, FromId = new TPeerUser { UserId = 19 },
                ReceiverId = 42, Message = edit.Message!
            }
        };
        var bytes = Transcoder.TranscodeRpcResultToClient(callback.ToBytes(), 228, "test", "Update", "Update");
        var reader = new TlBinaryReader(bytes);
        var decoded = reader.ReadBoxedObject(Registry.GetSchema(228)).ShouldBeOfType<TlObject>();
        decoded.Definition.ConstructorId.ShouldBe(0x9b380762u);
        decoded.Fields["message"].ShouldBeOfType<TlObject>().Definition.ConstructorId.ShouldBe(0xd9c6dc1au);
        reader.Remaining.ShouldBe(0);
    }

    [Fact]
    public void Layer_228_join_result_uses_the_query_id_constructor()
    {
        var response = new TChatInviteJoinResultWebView
        {
            BotId = 23,
            QueryId = 42,
            Users = [new TUserEmpty { Id = 23 }]
        };

        var bytes = Transcoder.TranscodeRpcResultToClient(
            response.ToBytes(), 228,
            "channels.joinChannel", "messages.ChatInviteJoinResult", "messages.ChatInviteJoinResult");
        var reader = new TlBinaryReader(bytes);
        var decoded = reader.ReadBoxedObject(Registry.GetSchema(228)).ShouldBeOfType<TlObject>();

        decoded.Definition.ConstructorId.ShouldBe(0x61ca29d3u);
        decoded.Fields["query_id"].ShouldBeOfType<TlLong>().Value.ShouldBe(42);
        reader.Remaining.ShouldBe(0);
    }
}
