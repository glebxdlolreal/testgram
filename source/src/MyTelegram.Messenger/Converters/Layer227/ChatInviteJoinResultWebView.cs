using System.Buffers;
using MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Converters.Layer227;

/// <summary>Layer 227 embeds WebViewResult. The gateway converts nested users to the client layer.</summary>
internal sealed class ChatInviteJoinResultWebView : IChatInviteJoinResult
{
    public uint ConstructorId => 0x2f51c337;
    public long BotId { get; set; }
    public required IWebViewResult WebView { get; set; }
    public required TVector<IUser> Users { get; set; }

    public void Serialize(IBufferWriter<byte> writer)
    {
        writer.Write(ConstructorId);
        writer.Write(BotId);
        writer.Write(WebView);
        writer.Write(Users);
    }

    public void Deserialize(ref ReadOnlyMemory<byte> buffer)
    {
        BotId = buffer.ReadInt64();
        WebView = buffer.Read<IWebViewResult>();
        Users = buffer.Read<TVector<IUser>>();
    }
}
