using System.Net;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Get link and embed info of a message in a <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.exportMessageLink"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ExportMessageLinkHandler(
    IChannelInputResolver channelInputResolver,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IOptions<MyTelegramMessengerServerOptions> options)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestExportMessageLink, MyTelegram.Schema.IExportedMessageLink>
{
    protected override async Task<IExportedMessageLink> HandleCoreAsync(
        IRequestInput input,
        RequestExportMessageLink obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        if (obj.Id <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channel))
        {
            return null!;
        }

        var message = await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(channelId, obj.Id));
        if (message == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return null!;
        }

        var baseUrl = NormalizeBaseUrl(options.Value.JoinChatDomain);
        var activeUsername = !string.IsNullOrEmpty(channel.UserName)
            ? channel.UserName
            : channel.Usernames?.FirstOrDefault(u => u.Active)?.Username;

        var linkPath = !string.IsNullOrEmpty(activeUsername)
            ? $"{baseUrl}/{activeUsername}/{obj.Id}"
            : $"{baseUrl}/c/{channelId}/{obj.Id}";

        var queryParts = new List<string>(2);
        var includeSingle = !obj.Grouped && message.GroupedId.HasValue;
        if (obj.Thread && message.TopMsgId is > 0)
        {
            queryParts.Add($"thread={message.TopMsgId.Value}");
        }

        if (includeSingle)
        {
            queryParts.Add("single");
        }

        var link = queryParts.Count > 0
            ? $"{linkPath}?{string.Join("&", queryParts)}"
            : linkPath;

        var html = string.Empty;
        if (!string.IsNullOrEmpty(activeUsername))
        {
            var encodedPost = WebUtility.HtmlEncode($"{activeUsername}/{obj.Id}");
            var singleAttr = includeSingle ? " data-single" : string.Empty;
            html = $"<script async src=\"https://telegram.org/js/telegram-widget.js?22\" data-telegram-post=\"{encodedPost}\" data-width=\"100%\"{singleAttr}></script>";
        }

        return new TExportedMessageLink
        {
            Link = link,
            Html = html
        };
    }

    private static string NormalizeBaseUrl(string? joinChatDomain)
    {
        if (string.IsNullOrWhiteSpace(joinChatDomain))
        {
            return "https://t.me";
        }

        var trimmed = joinChatDomain.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = $"https://{trimmed}";
        }

        return trimmed;
    }
}
