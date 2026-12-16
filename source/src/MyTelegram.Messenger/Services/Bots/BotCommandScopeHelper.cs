using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Shared scope parsing and MongoDB filter builders for <c>bot_commands</c> across
/// <c>bots.setBotCommands</c>, <c>bots.getBotCommands</c>, <c>bots.resetBotCommands</c>,
/// <c>bots.sendCustomRequest</c>, and <c>users.getFullUser</c>.
/// </summary>
internal static class BotCommandScopeHelper
{
    internal static TBotCommand ToCommand(BsonDocument row) => new()
    {
        Command = row.GetValue("Command", "").AsString,
        Description = row.GetValue("Description", "").AsString,
        Ephemeral = row.GetValue("Ephemeral", false).ToBoolean()
    };

    public static (string ScopeType, long? PeerId, long? UserId) ResolveScope(
        IRequestInput input,
        IBotCommandScope scope)
    {
        var scopeType = scope.GetType().Name;
        long? peerId = null;
        long? scopeUserId = null;

        switch (scope)
        {
            case TBotCommandScopeDefault:
            case TBotCommandScopeUsers:
            case TBotCommandScopeChats:
            case TBotCommandScopeChatAdmins:
                break;

            case TBotCommandScopePeer scopePeer:
                peerId = ResolveAnyPeerId(input, scopePeer.Peer);
                if (!peerId.HasValue)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }
                break;

            case TBotCommandScopePeerAdmins scopePeerAdmins:
                peerId = ResolveGroupOrChannelPeerId(scopePeerAdmins.Peer);
                if (!peerId.HasValue)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }
                break;

            case TBotCommandScopePeerUser scopePeerUser:
                peerId = ResolveAnyPeerId(input, scopePeerUser.Peer);
                if (!peerId.HasValue)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                scopeUserId = ResolveUserId(input, scopePeerUser.UserId);
                if (!scopeUserId.HasValue)
                {
                    RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                }
                break;

            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                break;
        }

        return (scopeType, peerId, scopeUserId);
    }

    public static FilterDefinition<BsonDocument> BuildFilter(
        long botId,
        string scopeType,
        long? peerId,
        long? scopeUserId,
        string langCode)
    {
        var filters = new List<FilterDefinition<BsonDocument>>
        {
            Builders<BsonDocument>.Filter.Eq("BotId", botId),
            Builders<BsonDocument>.Filter.Eq("ScopeType", scopeType),
            Builders<BsonDocument>.Filter.Eq("PeerId", peerId.HasValue ? (BsonValue)peerId.Value : BsonNull.Value),
            Builders<BsonDocument>.Filter.Eq("LangCode", langCode)
        };

        if (scopeUserId.HasValue)
        {
            filters.Add(Builders<BsonDocument>.Filter.Eq("UserId", scopeUserId.Value));
        }
        else
        {
            filters.Add(Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("UserId", BsonNull.Value),
                Builders<BsonDocument>.Filter.Exists("UserId", false)));
        }

        return Builders<BsonDocument>.Filter.And(filters);
    }

    public static string NormalizeLangCode(string? langCode)
        => string.IsNullOrWhiteSpace(langCode) ? string.Empty : langCode.Trim().ToLowerInvariant();

    public static List<string> BuildLanguageFallbackChain(string? callerLangCode)
    {
        var langs = new List<string>(3);
        var normalized = NormalizeLangCode(callerLangCode);
        if (!string.IsNullOrEmpty(normalized))
        {
            langs.Add(normalized);
            var sep = normalized.IndexOfAny(['-', '_']);
            if (sep > 0)
            {
                var baseLang = normalized[..sep];
                if (!langs.Contains(baseLang, StringComparer.OrdinalIgnoreCase))
                {
                    langs.Add(baseLang);
                }
            }
        }

        langs.Add(string.Empty);
        return langs;
    }

    private static long? ResolveAnyPeerId(IRequestInput input, IInputPeer? peer) => peer switch
    {
        TInputPeerSelf => input.UserId,
        TInputPeerUser peerUser => peerUser.UserId,
        TInputPeerUserFromMessage peerUserFromMsg => peerUserFromMsg.UserId,
        TInputPeerChat peerChat => peerChat.ChatId,
        TInputPeerChannel peerChannel => peerChannel.ChannelId,
        TInputPeerChannelFromMessage peerChannelFromMsg => peerChannelFromMsg.ChannelId,
        _ => null
    };

    private static long? ResolveGroupOrChannelPeerId(IInputPeer? peer) => peer switch
    {
        TInputPeerChat peerChat => peerChat.ChatId,
        TInputPeerChannel peerChannel => peerChannel.ChannelId,
        TInputPeerChannelFromMessage peerChannelFromMsg => peerChannelFromMsg.ChannelId,
        _ => null
    };

    private static long? ResolveUserId(IRequestInput input, IInputUser? user) => user switch
    {
        TInputUserSelf => input.UserId,
        TInputUser inputUser => inputUser.UserId,
        TInputUserFromMessage userFromMsg => userFromMsg.UserId,
        _ => null
    };
}
