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
        schema.FunctionsByName.ShouldNotContainKey("ephemeral.editMessage");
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
