using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace MyTelegram.GatewayServer.Extensions;

public static partial class LoggerExtensions
{
    [LoggerMessage(
        2001,
        LogLevel.Warning,
        "Cannot find cached client information; skipping message sending. ConnectionId: {ConnectionId}",
        EventName = "CachedClientInfoNotFound")]
    public static partial void CachedClientInfoNotFound(this ILogger logger, string connectionId);

    [LoggerMessage(
        2002,
        LogLevel.Warning,
        "Cannot find cached client information; skipping message sending. ConnectionId: {ConnectionId}, AuthKeyId: {AuthKeyId}",
        EventName = "CachedClientInfoNotFound2")]
    public static partial void CachedClientInfoNotFound2(this ILogger logger, string connectionId, long authKeyId);

    [LoggerMessage(
        2003,
        LogLevel.Information,
        "[ConnectionId: {ConnectionId}] New client connected. DCId: {DcId}, LocalPort: {LocalPort} ({ConnectionType}), RemoteEndpoint: {RemoteEndPoint}, connection count: {ConnectionCount}.",
        EventName = "NewClientConnected")]
    public static partial void NewClientConnected(
        this ILogger logger,
        string connectionId,
        int? dcId,
        int? localPort,
        ConnectionType? connectionType,
        EndPoint? remoteEndPoint,
        int connectionCount);

    [LoggerMessage(
        2004,
        LogLevel.Information,
        "[ConnectionId: {ConnectionId}] New client connected using proxy protocol v2. DCId: {DcId}, LocalPort: {LocalPort} ({ConnectionType}), RemoteEndpoint: {RemoteEndPoint}(Proxy: {ProxyEndPoint}), connection count: {ConnectionCount}.",
        EventName = "NewClientConnectedWithProxyProtocol")]
    public static partial void NewClientConnectedWUsingProxyProtocolV2(
        this ILogger logger,
        string connectionId,
        int? dcId,
        int? localPort,
        ConnectionType? connectionType,
        EndPoint? remoteEndPoint,
        EndPoint? proxyEndPoint,
        int connectionCount);

    [LoggerMessage(
        2005,
        LogLevel.Information,
        "[ConnectionId: {ConnectionId}] Client disconnected, DcId: {DcId}, RemoteEndPoint: {RemoteEndPoint}, AuthKeyId: {AuthKeyId}",
        EventName = "ClientDisconnected")]
    public static partial void ClientDisconnected(
        this ILogger logger,
        string connectionId,
        int? dcId,
        EndPoint? remoteEndPoint,
        long authKeyId);

    [LoggerMessage(
        2006,
        LogLevel.Warning,
        "Parse proxy protocol failed, LocalEndPoint: {@LocalAddress}:{Port}, RemoteEndPoint: {@RemoteAddress}:{RemotePort}",
        EventName = "ParseProxyProtocolFailed")]
    public static partial void ParseProxyProtocolFailed(
        this ILogger logger,
        IPAddress? localAddress,
        int? port,
        IPAddress? remoteAddress,
        int? remotePort);

    [LoggerMessage(
        2007,
        LogLevel.Warning,
        "PROXY protocol v2 is enabled on port {Port} without TrustedProxies: every client can send a PROXY header and choose its IP address",
        EventName = "ProxyProtocolTrustsAllConnections")]
    public static partial void ProxyProtocolTrustsAllConnections(this ILogger logger, int port);

    [LoggerMessage(
        2008,
        LogLevel.Information,
        "Request path is not allowed: {Path}",
        EventName = "RequestPathNotAllowed")]
    public static partial void RequestPathNotAllowed(this ILogger logger, string path);

    [LoggerMessage(
        2009,
        LogLevel.Warning,
        "Outgoing queue of the connection is full, closing the connection. ConnectionId: {ConnectionId}",
        EventName = "OutgoingQueueFull")]
    public static partial void OutgoingQueueFull(this ILogger logger, string? connectionId);

    [LoggerMessage(
        2010,
        LogLevel.Warning,
        "Outgoing queue of the connection is full, closing the connection. ConnectionId: {ConnectionId}, AuthKeyId: {AuthKeyId}",
        EventName = "OutgoingQueueFullWithAuthKey")]
    public static partial void OutgoingQueueFullWithAuthKey(this ILogger logger, string? connectionId, long authKeyId);

    [LoggerMessage(
        2011,
        LogLevel.Debug,
        "Pending quick ack requests discarded on close. ConnectionId: {ConnectionId}, Count: {Count}",
        EventName = "PendingQuickAcksDiscarded")]
    public static partial void PendingQuickAcksDiscarded(this ILogger logger, string? connectionId, int count);

    [LoggerMessage(
        2012,
        LogLevel.Error,
        "Connection worker failed. ConnectionId: {ConnectionId}",
        EventName = "ConnectionWorkerFailed")]
    public static partial void ConnectionWorkerFailed(this ILogger logger, Exception exception, string? connectionId);

    [LoggerMessage(
        2013,
        LogLevel.Debug,
        "Connection closed by the client with unprocessed bytes. ConnectionId: {ConnectionId}, Count: {Count}",
        EventName = "ConnectionClosedWithUnprocessedBytes")]
    public static partial void ConnectionClosedWithUnprocessedBytes(this ILogger logger, string? connectionId, long count);

    [LoggerMessage(
        2014,
        LogLevel.Information,
        "Closing the connection because of an MTProto transport error. ConnectionId: {ConnectionId}, Error: {Message}",
        EventName = "ConnectionClosedOnTransportError")]
    public static partial void ConnectionClosedOnTransportError(this ILogger logger, string? connectionId, string? message);

    [LoggerMessage(
        2015,
        LogLevel.Error,
        "Failed to process received data, closing the connection. ConnectionId: {ConnectionId}",
        EventName = "ReceivedDataProcessingFailed")]
    public static partial void ReceivedDataProcessingFailed(this ILogger logger, Exception exception, string? connectionId);

    [LoggerMessage(
        2016,
        LogLevel.Debug,
        "Quick ack sent. ConnectionId: {ConnectionId}, QuickAckToken: {QuickAckToken:x8}",
        EventName = "QuickAckSent")]
    public static partial void QuickAckSent(this ILogger logger, string? connectionId, uint quickAckToken);

    [LoggerMessage(
        2017,
        LogLevel.Debug,
        "Too many pending quick ack requests, the request is ignored. ConnectionId: {ConnectionId}",
        EventName = "TooManyPendingQuickAcks")]
    public static partial void TooManyPendingQuickAcks(this ILogger logger, string? connectionId);

    [LoggerMessage(
        2018,
        LogLevel.Debug,
        "WebSocket receive loop ended with an error. ConnectionId: {ConnectionId}",
        EventName = "WebSocketReceiveLoopFailed")]
    public static partial void WebSocketReceiveLoopFailed(this ILogger logger, Exception exception, string? connectionId);

    [LoggerMessage(
        2019,
        LogLevel.Debug,
        "WebSocket send loop ended with an error. ConnectionId: {ConnectionId}",
        EventName = "WebSocketSendLoopFailed")]
    public static partial void WebSocketSendLoopFailed(this ILogger logger, Exception exception, string? connectionId);

    [LoggerMessage(
        2020,
        LogLevel.Information,
        "Closing the WebSocket because of an MTProto transport error. ConnectionId: {ConnectionId}, Error: {Message}",
        EventName = "WebSocketClosedOnTransportError")]
    public static partial void WebSocketClosedOnTransportError(this ILogger logger, string? connectionId, string? message);

    [LoggerMessage(
        2021,
        LogLevel.Error,
        "Failed to process WebSocket data, closing the connection. ConnectionId: {ConnectionId}",
        EventName = "WebSocketDataProcessingFailed")]
    public static partial void WebSocketDataProcessingFailed(this ILogger logger, Exception exception, string? connectionId);

    [LoggerMessage(
        2022,
        LogLevel.Debug,
        "Quick ack dropped, the connection is closed. ConnectionId: {ConnectionId}, QuickAckToken: {QuickAckToken:x8}",
        EventName = "QuickAckDropped")]
    public static partial void QuickAckDropped(this ILogger logger, uint quickAckToken, string? connectionId);

    [LoggerMessage(
        2023,
        LogLevel.Debug,
        "Quick ack dropped. ConnectionId: {ConnectionId}, QuickAckToken: {QuickAckToken:x8}, Reason: {Reason}",
        EventName = "QuickAckRejected")]
    public static partial void QuickAckRejected(this ILogger logger, uint quickAckToken, QuickAckAcceptResult reason, string? connectionId);

    [LoggerMessage(
        2024,
        LogLevel.Debug,
        "Client connection reset or aborted. ConnectionId: {ConnectionId}, Reason: {Message}",
        EventName = "ConnectionResetByPeer")]
    public static partial void ConnectionResetByPeer(this ILogger logger, string? connectionId, string? message);
}
