using System.Text.Json;
using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Services.Wallets;

public sealed partial class WalletService
{
    private async Task<JsonElement> Connect(IRequestInput input, string operation, object data)
    {
        var wallet = Owned(await registry.Read(), input.UserId);
        return await engine.Call(operation, new
        {
            wallet.Generation, wallet.Address, wallet.Anchor, wallet.PublicKey,
            authorization = input.PermAuthKeyId.ToString(), data
        });
    }

    internal async Task NotifyConnectRequests(IMessageAppService messages)
    {
        var requests = await engine.Call("notifications", new { });
        if (requests.GetArrayLength() == 0) return;
        var owners = (await registry.Read()).Accounts.Values.Where(x => x.Owner > 0)
            .ToDictionary(x => x.Generation, x => x.Owner);
        foreach (var item in requests.EnumerateArray())
        {
            if (!owners.TryGetValue(item.Text("owner"), out var owner)) continue;
            var id = item.Number("id");
            int msgId;
            if (item.GetProperty("msgId").ValueKind == JsonValueKind.Null)
            {
                msgId = await idsGenerator.NextIdAsync(IdType.MessageId, owner);
                if (!(await engine.Call("assign", new { id, msgId })).GetBoolean()) continue;
            }
            else msgId = (int)item.Number("msgId");

            var action = new TMessageActionWalletTonConnectRequest
            {
                SessionId = item.Number("session"), Expires = (int)item.Number("expires"),
                Topic = item.Optional("topic"), TraceId = item.Optional("trace"), DappName = item.Optional("name")
            };
            var request = RequestInfo.Empty with { UserId = owner, RequestId = Guid.NewGuid(), IsSubRequest = true, Date = Now };
            await messages.SendMessageAsync([new SendMessageInput(request, owner, new Peer(PeerType.Self, owner),
                string.Empty, WalletNetwork.IsMainnet ? id : -id,
                sendMessageType: SendMessageType.MessageService, messageType: MessageType.Text,
                messageAction: action, messageId: msgId)]);
            await engine.Call("notified", new { id, msgId });
            if (action.Topic == "disconnect")
                await sender.PushMessageToPeerAsync(new Peer(PeerType.User, owner), Updates(
                    new TUpdateWalletTonConnectPendingDisconnect { SessionIds = new TVector<long>(action.SessionId) }));
        }
    }

    private static TTonConnectSession Session(JsonElement result)
    {
        var session = new TTonConnectSession
        {
            Id = result.Number("id"), Nonce = result.GetProperty("nonce").GetBytesFromBase64(),
            DappClientId = result.Text("dappClientId"), ClientId = result.Optional("clientId"),
            Date = (int)result.Number("date"), Pending = result.Text("status") == "pending",
            Closed = result.Text("status") == "closed"
        };
        if (result.TryGetProperty("manifest", out var manifest))
            session.Manifest = new TTonConnectManifest { Name = manifest.Text("name"), Url = manifest.Text("url") };
        else session.ManifestError = 1;
        return session;
    }

    public async Task<ITonConnectSession> TonConnectCreateSession(IRequestInput input, RequestTonConnectCreateSession obj) =>
        Session(await Connect(input, "createSession", new { obj.DappClientId, obj.ManifestUrl }));

    public async Task<ITonConnectChallenge> TonConnectRegisterKey(IRequestInput input, RequestTonConnectRegisterKey obj)
    {
        var data = await Connect(input, "registerKey", new { sessionId = obj.SessionId.ToString(), obj.ClientId });
        return new TTonConnectChallenge { EventId = data.Number("eventId"), Challenge = data.GetProperty("challenge").GetBytesFromBase64() };
    }

    public async Task<ITonConnectPending> TonConnectGetPending(IRequestInput input, RequestTonConnectGetPending obj)
    {
        var data = await Connect(input, "pending", new { sessionId = obj.SessionId?.ToString(), obj.DappClientId });
        var session = Session(data);
        return new TTonConnectPending
        {
            Session = session,
            Requests = new TVector<ITonConnectRequest>(data.GetProperty("requests").EnumerateArray().Select(x =>
                new TTonConnectRequest { SessionId = session.Id, MsgId = (int)x.Number("msgId"), Expires = (int)x.Number("expires"),
                    Body = x.GetProperty("body").GetBytesFromBase64(), Topic = x.Optional("topic"), TraceId = x.Optional("traceId") }))
        };
    }

    public async Task<ITonConnectSessions> TonConnectGetSessions(IRequestInput input, RequestTonConnectGetSessions _)
    {
        var data = await Connect(input, "sessions", new { });
        return new TTonConnectSessions { Sessions = new TVector<ITonConnectSession>(data.EnumerateArray().Select(Session)) };
    }

    public async Task<ITonConnectNextEventId> TonConnectNextEventId(IRequestInput input, RequestTonConnectNextEventId obj) =>
        new TTonConnectNextEventId { EventId = (await Connect(input, "next", new { sessionId = obj.SessionId.ToString() })).Number("eventId") };

    public async Task<IBool> TonConnectClaimRequest(IRequestInput input, RequestTonConnectClaimRequest obj)
    {
        await Connect(input, "claim", new { sessionId = obj.SessionId.ToString(), obj.MsgId, obj.AppRequestId, obj.ChallengeAnswer, obj.Declined });
        await StarGifts.StarGiftMessageEdits.UpdateAsync(queries, commands, logger, input.UserId, obj.MsgId, action =>
        {
            if (action is not TMessageActionWalletTonConnectRequest request || request.SessionId != obj.SessionId)
                return null;
            request.Accepted = !obj.Declined;
            request.Declined = obj.Declined;
            return request;
        });
        return new TBoolTrue();
    }

    public async Task<IBool> TonConnectSubmitResponse(IRequestInput input, RequestTonConnectSubmitResponse obj)
    {
        await Connect(input, "respond", new { sessionId = obj.SessionId.ToString(), obj.MsgId, obj.Body, obj.TraceId });
        return new TBoolTrue();
    }

    private async Task<IBool> ChangeSession(IRequestInput input, string operation, object data)
    {
        var session = Session(await Connect(input, operation, data));
        await sender.PushMessageToPeerAsync(new Peer(PeerType.User, input.UserId),
            Updates(new TUpdateWalletTonConnectSession { Session = session }));
        return new TBoolTrue();
    }

    public Task<IBool> TonConnectSubmitConnectResult(IRequestInput input, RequestTonConnectSubmitConnectResult obj) =>
        ChangeSession(input, "submit", new { sessionId = obj.SessionId.ToString(), obj.Error, obj.ChallengeAnswer, obj.Body, obj.TraceId });

    public Task<IBool> TonConnectCloseSession(IRequestInput input, RequestTonConnectCloseSession obj) =>
        ChangeSession(input, "close", new { sessionId = obj.SessionId.ToString(), obj.Body });

    public async Task<long> BeginOAuth(IRequestInput input, string clientId, string domain)
    {
        Require(config.GetBoolValue("wallet_available", false));
        var session = await Connect(input, "createSession", new { dappClientId = clientId,
            manifestUrl = $"https://{domain}/tonconnect-manifest.json", oauth = true });
        return session.Number("id");
    }

    public async Task AcceptOAuth(IRequestInput input, long bot, string domain, string clientId, long? id,
        IInputTonConnectOauthSession? grant)
    {
        Require(grant is TInputTonConnectOauthSession { Proof: TWalletOwnershipProof } session && session.SessionId == id,
            "WALLET_PROOF_INVALID");
        var data = (TInputTonConnectOauthSession)grant!;
        var proof = (TWalletOwnershipProof)data.Proof;
        await ChangeSession(input, "oauth", new { sessionId = data.SessionId.ToString(), data.Body, data.ChallengeAnswer,
            domain, clientId, payload = $"tc-login:{bot}:{clientId}:{id}", proof.Timestamp, proof.Signature });
    }
}
