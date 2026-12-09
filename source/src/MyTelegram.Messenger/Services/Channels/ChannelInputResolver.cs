namespace MyTelegram.Messenger.Services.Channels;

/// <summary>
/// Resolves <see cref="IInputChannel"/> arguments (<c>inputChannel</c>,
/// <c>inputChannelFromMessage</c>, <c>inputChannelEmpty</c>) uniformly across all
/// <c>channels.*</c> handlers, validating either the access hash or the cited message context.
/// See https://corefork.telegram.org/type/InputChannel and https://corefork.telegram.org/api/min
/// </summary>
public interface IChannelInputResolver
{
    /// <summary>
    /// Validates <paramref name="inputChannel"/> and returns its channel ID.
    /// Throws <c>CHANNEL_INVALID</c> for null or <c>inputChannelEmpty</c>.
    /// </summary>
    Task<long> ResolveChannelIdAsync(IRequestInput input, IInputChannel? inputChannel);

    /// <summary>
    /// Validates an optional <see cref="IInputChannel"/>; returns <c>null</c> for null or
    /// <c>inputChannelEmpty</c>.
    /// </summary>
    Task<long?> ResolveOptionalChannelIdAsync(IRequestInput input, IInputChannel? inputChannel);

    /// <summary>
    /// Validates <paramref name="inputChannel"/> and returns a <see cref="Peer"/> with
    /// <see cref="PeerType.Channel"/>.
    /// </summary>
    Task<Peer> ResolveChannelPeerAsync(IRequestInput input, IInputChannel? inputChannel);
}

public sealed class ChannelInputResolver(
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver)
    : IChannelInputResolver, ITransientDependency
{
    public async Task<long> ResolveChannelIdAsync(IRequestInput input, IInputChannel? inputChannel)
    {
        switch (inputChannel)
        {
            case TInputChannel channel:
                if (channel.ChannelId <= 0)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                await accessHashHelper2.CheckAccessHashAsync(input, channel);
                return channel.ChannelId;

            case TInputChannelFromMessage fromMessage:
                return await fromMessagePeerResolver.ResolveChannelIdAsync(
                    input,
                    fromMessage.Peer,
                    fromMessage.MsgId,
                    fromMessage.ChannelId);

            default:
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                return 0;
        }
    }

    public async Task<long?> ResolveOptionalChannelIdAsync(IRequestInput input, IInputChannel? inputChannel)
    {
        if (inputChannel is null or TInputChannelEmpty)
        {
            return null;
        }

        return await ResolveChannelIdAsync(input, inputChannel);
    }

    public async Task<Peer> ResolveChannelPeerAsync(IRequestInput input, IInputChannel? inputChannel)
    {
        var channelId = await ResolveChannelIdAsync(input, inputChannel);
        return new Peer(PeerType.Channel, channelId);
    }
}
