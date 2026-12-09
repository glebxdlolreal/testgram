using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services.Help;

[BsonIgnoreExtraElements]
internal sealed class HelpUserInfoDocument
{
    [BsonId]
    public long UserId { get; set; }

    public string Message { get; set; } = string.Empty;
    public byte[]? EntitiesBytes { get; set; }
    public string Author { get; set; } = string.Empty;
    public long AuthorUserId { get; set; }
    public int Date { get; set; }
}

internal static class HelpUserInfoHelper
{
    public const string CollectionName = "help_user_info";

    public static async Task<IUserReadModel> EnsureSupportStaffAsync(
        IRequestInput input,
        IUserAppService userAppService,
        IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    {
        if (input.UserId <= 0)
        {
            RpcErrors.RpcErrors403.UserInvalid.ThrowRpcError();
        }

        var caller = await userAppService.GetAsync((long?)input.UserId);
        var isConfiguredSupport = !string.IsNullOrWhiteSpace(options.CurrentValue.SupportUserId)
                                  && long.TryParse(options.CurrentValue.SupportUserId, out var cfgSupportId)
                                  && cfgSupportId > 0
                                  && input.UserId == cfgSupportId;

        var isSupport = caller is { Support: true }
                        || input.UserId == MyTelegramConsts.DefaultSupportUserId
                        || isConfiguredSupport;

        if (!isSupport)
        {
            RpcErrors.RpcErrors403.UserInvalid.ThrowRpcError();
        }

        return caller!;
    }

    public static async Task<long> ResolveTargetUserIdAsync(
        IRequestInput input,
        IInputUser inputUser,
        IAccessHashHelper2 accessHashHelper,
        IUserAppService userAppService,
        IFromMessagePeerResolver? fromMessagePeerResolver)
    {
        long targetUserId;
        switch (inputUser)
        {
            case TInputUserSelf:
                targetUserId = input.UserId;
                break;

            case TInputUser u:
                await accessHashHelper.CheckAccessHashAsync(input, u.UserId, u.AccessHash, AccessHashType.User);
                targetUserId = u.UserId;
                break;

            case TInputUserFromMessage fromMsg:
                if (fromMessagePeerResolver == null)
                {
                    RpcErrors.RpcErrors403.UserInvalid.ThrowRpcError();
                }

                targetUserId = await fromMessagePeerResolver!.ResolveUserIdAsync(
                    input, fromMsg.Peer, fromMsg.MsgId, fromMsg.UserId);
                break;

            default:
                RpcErrors.RpcErrors403.UserInvalid.ThrowRpcError();
                return 0;
        }

        if (targetUserId <= 0)
        {
            RpcErrors.RpcErrors403.UserInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync((long?)targetUserId);
        if (targetUser == null)
        {
            RpcErrors.RpcErrors403.UserInvalid.ThrowRpcError();
        }

        return targetUserId;
    }

    public static void ValidateEntityBounds(string message, IEnumerable<IMessageEntity>? entities)
    {
        if (entities == null)
        {
            return;
        }

        var utf16Length = message.Length;
        foreach (var entity in entities)
        {
            if (entity.Offset < 0 || entity.Length <= 0 || (long)entity.Offset + entity.Length > utf16Length)
            {
                RpcErrors.RpcErrors400.EntityBoundsInvalid.ThrowRpcError();
            }
        }
    }

    public static TVector<IMessageEntity> DeserializeEntities(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
        {
            return [];
        }

        try
        {
            return bytes.ToTObject<TVector<IMessageEntity>>() ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static string FormatAuthor(IUserReadModel? caller, long userId)
    {
        if (caller != null)
        {
            var full = string.Join(" ", new[] { caller.FirstName, caller.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
            if (!string.IsNullOrEmpty(full))
            {
                return full;
            }

            if (!string.IsNullOrWhiteSpace(caller.UserName))
            {
                return caller.UserName;
            }
        }

        return $"Support #{userId}";
    }
}
