using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.QueryServer.Services;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Upload;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MyTelegram.Messenger.QueryServer.BackgroundServices;

/// <summary>
/// Keeps file/download-lane RPCs away from the closed-source file-server binary when
/// they actually belong to messenger. Some session-server paths publish directly to
/// the file-server queue, so query-server owns the legacy ingress and forwards only
/// real file operations to a private file-server queue.
/// </summary>
public sealed class FileDownloadLaneRouter(
    ILogger<FileDownloadLaneRouter> logger,
    IOptionsMonitor<RabbitMqOptions> rabbitMqOptions,
    IRabbitMqSerializer rabbitMqSerializer,
    MessengerQueryDataProcessor queryDataProcessor,
    IFileReferenceHelper fileReferenceHelper,
    IUserAccessHashKeyCache userAccessHashKeyCache,
    IPremiumTransferSpeedLimiter speedLimiter,
    IObjectMessageSender objectMessageSender)
    : BackgroundService, IFileDownloadLaneRouter, IDisposable
{
    private const string SourceExchange = "mytelegram_exchange";
    private const string FileDownloadIngressExchange = "mytelegram_file_download_exchange";
    private const string FileServerExchange = "mytelegram_file_server_exchange";
    private const string QueryServerQueue = "MyTelegramMessengerQueryServer";
    private const string DirectFileServerQueue = "MyTelegramFileServer";
    private const string FileServerQueue = "MyTelegramFileServerRaw";
    private const uint InputGroupCallStreamConstructorId = 0x0598a92a;
    private const uint InputTakeoutFileLocationConstructorId = 0x29be5899;
    private const uint UploadMediaLayerNConstructorId = 0x519bc2b1;
    private const uint GetGroupCallStreamChannelsConstructorId = 0x1ab21940;
    private const uint GetFileHashesConstructorId = 0x9156982a;
    private const uint GetCdnFileHashesConstructorId = 0x91dc3f31;
    private const uint ReuploadCdnFileConstructorId = 0x9b2754a8;
    private const uint GetWebFileConstructorId = 0x24e6818d;
    private const uint GetCdnFileConstructorId = 0x395f69da;
    private const int FloodErrorCode = 420;

    private static bool IsMessengerHandledUploadRpc(uint objectId) => objectId is
        GetGroupCallStreamChannelsConstructorId or GetFileHashesConstructorId
        or GetCdnFileHashesConstructorId
        or ReuploadCdnFileConstructorId
        or GetWebFileConstructorId
        or GetCdnFileConstructorId;

    // What a getFile is charged when its limit cannot be read: the largest part clients ask for.
    private const int MaxGetFileLimit = 1024 * 1024;
    private const int MaxPooledPublishChannels = 32;
    private const ushort DirectConsumerPrefetchCount = 256;
    private const ushort DirectConsumerDispatchConcurrency = 16;
    private static readonly CreateChannelOptions FastPublishChannelOptions = new(
        publisherConfirmationsEnabled: false,
        publisherConfirmationTrackingEnabled: false);
    private static readonly CreateChannelOptions DirectConsumerChannelOptions = new(
        publisherConfirmationsEnabled: false,
        publisherConfirmationTrackingEnabled: false,
        consumerDispatchConcurrency: DirectConsumerDispatchConcurrency);
    private static readonly BasicProperties TransientProperties = new()
    {
        DeliveryMode = DeliveryModes.Transient
    };
    private static readonly string[] RoutedKeys =
    [
        nameof(DownloadDataReceivedEvent),
        nameof(UploadDataReceivedEvent)
    ];

    private readonly SemaphoreSlim _topologyLock = new(1, 1);
    private readonly SemaphoreSlim _publishChannelPoolLimiter = new(MaxPooledPublishChannels, MaxPooledPublishChannels);
    private readonly ConcurrentBag<IChannel> _publishChannels = new();
    private readonly SemaphoreSlim _directAckLock = new(1, 1);
    private IConnection? _connection;
    private IChannel? _topologyChannel;
    private IChannel? _directConsumerChannel;
    private int _topologyReady;

    public async Task ForwardAsync(DownloadDataReceivedEvent eventData)
    {
        await ForwardAsync(eventData, nameof(DownloadDataReceivedEvent));
    }

    public async Task ForwardAsync(UploadDataReceivedEvent eventData)
    {
        await ForwardAsync(eventData, nameof(UploadDataReceivedEvent));
    }

    private async Task ForwardAsync(DataReceivedEvent eventData, string routingKey)
    {
        if (await TryRejectUnsupportedUploadMediaAsync(eventData) || await TryThrottleAsync(eventData))
        {
            return;
        }

        using var writer = new CommunityToolkit.HighPerformance.Buffers.ArrayPoolBufferWriter<byte>();
        rabbitMqSerializer.Serialize(writer, eventData);
        await ForwardRawAsync(writer.WrittenMemory, routingKey);
    }

    private async Task ForwardRawAsync(ReadOnlyMemory<byte> body, string routingKey)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (Volatile.Read(ref _topologyReady) == 0 || _connection is not { IsOpen: true })
            {
                await EnsureTopologyIfNeededAsync(CancellationToken.None).ConfigureAwait(false);
            }

            var channel = await RentPublishChannelAsync(CancellationToken.None).ConfigureAwait(false);
            var usable = false;
            try
            {
                await channel.BasicPublishAsync(
                    exchange: FileServerExchange,
                    routingKey: routingKey,
                    mandatory: false,
                    basicProperties: TransientProperties,
                    body: body).ConfigureAwait(false);
                usable = true;
                return;
            }
            catch (Exception) when (attempt == 0)
            {
                if (_connection is not { IsOpen: true })
                {
                    Volatile.Write(ref _topologyReady, 0);
                }
            }
            finally
            {
                await ReturnPublishChannelAsync(channel, usable).ConfigureAwait(false);
            }
        }
    }

    private async Task<IChannel> RentPublishChannelAsync(CancellationToken cancellationToken)
    {
        await _publishChannelPoolLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (_publishChannels.TryTake(out var pooled))
            {
                if (pooled.IsOpen)
                {
                    return pooled;
                }

                await pooled.DisposeAsync().ConfigureAwait(false);
            }

            var conn = _connection;
            if (conn is null || !conn.IsOpen)
            {
                await EnsureTopologyIfNeededAsync(cancellationToken).ConfigureAwait(false);
                conn = _connection;
            }

            if (conn is null || !conn.IsOpen)
            {
                throw new InvalidOperationException("RabbitMQ connection is not open for file download lane forwarding");
            }

            return await conn.CreateChannelAsync(FastPublishChannelOptions, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _publishChannelPoolLimiter.Release();
            throw;
        }
    }

    private async Task ReturnPublishChannelAsync(IChannel channel, bool usable)
    {
        try
        {
            if (usable && channel.IsOpen)
            {
                _publishChannels.Add(channel);
                return;
            }

            await channel.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _publishChannelPoolLimiter.Release();
        }
    }

    private async Task EnsureTopologyIfNeededAsync(CancellationToken cancellationToken)
    {
        await _topologyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _topologyReady) == 1 && _connection is { IsOpen: true })
            {
                return;
            }

            await EnsureTopologyCoreAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _topologyReady, 1);
        }
        finally
        {
            _topologyLock.Release();
        }
    }

    public override void Dispose()
    {
        _directConsumerChannel?.Dispose();
        _topologyChannel?.Dispose();
        while (_publishChannels.TryTake(out var ch))
        {
            ch.Dispose();
        }
        _connection?.Dispose();
        _topologyLock.Dispose();
        _publishChannelPoolLimiter.Dispose();
        _directAckLock.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EnsureTopologyAsync(stoppingToken);
                await EnsureDirectFileServerConsumerAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to maintain filtered file download lane");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task EnsureDirectFileServerConsumerAsync(CancellationToken cancellationToken)
    {
        if (_connection is null || !_connection.IsOpen)
        {
            return;
        }

        if (_directConsumerChannel is { IsOpen: true })
        {
            return;
        }

        _directConsumerChannel?.Dispose();
        _directConsumerChannel = await _connection.CreateChannelAsync(DirectConsumerChannelOptions, cancellationToken: cancellationToken);
        _directConsumerChannel.CallbackExceptionAsync += (_, ea) =>
        {
            logger.LogWarning(ea.Exception, "Error with direct file-server queue consumer channel");
            return Task.CompletedTask;
        };

        await _directConsumerChannel.QueueDeclareAsync(
            queue: DirectFileServerQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);
        await _directConsumerChannel.BasicQosAsync(0, DirectConsumerPrefetchCount, false, cancellationToken);

        var consumer = new AsyncEventingBasicConsumer(_directConsumerChannel);
        consumer.ReceivedAsync += OnDirectFileServerMessageReceived;

        await _directConsumerChannel.BasicConsumeAsync(
            queue: DirectFileServerQueue,
            autoAck: false,
            consumer: consumer,
            cancellationToken: cancellationToken);

        logger.LogInformation("Direct file-server queue interceptor started on {Queue}", DirectFileServerQueue);
    }

    private async Task OnDirectFileServerMessageReceived(object sender, BasicDeliverEventArgs eventArgs)
    {
        var acked = false;
        try
        {
            await ProcessDirectFileServerMessageAsync(eventArgs.RoutingKey, eventArgs.Body).ConfigureAwait(false);
            acked = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to process direct file-server queue message, routingKey: {RoutingKey}", eventArgs.RoutingKey);
        }

        await _directAckLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var ch = _directConsumerChannel;
            if (ch is not { IsOpen: true })
            {
                return;
            }

            if (acked)
            {
                await ch.BasicAckAsync(eventArgs.DeliveryTag, multiple: false).ConfigureAwait(false);
            }
            else
            {
                await ch.BasicNackAsync(eventArgs.DeliveryTag, multiple: false, requeue: true).ConfigureAwait(false);
            }
        }
        finally
        {
            _directAckLock.Release();
        }
    }

    private async Task ProcessDirectFileServerMessageAsync(string routingKey, ReadOnlyMemory<byte> body)
    {
        switch (routingKey)
        {
            case nameof(UploadDataReceivedEvent):
            {
                var eventData = rabbitMqSerializer.Deserialize<UploadDataReceivedEvent>(body);
                if (await TryRejectUnsupportedUploadMediaAsync(eventData) ||
                    await TryRerouteGroupCallStreamFileAsync(eventData) ||
                    await TryThrottleAsync(eventData))
                {
                    return;
                }

                await ForwardRawAsync(body, nameof(UploadDataReceivedEvent));
                return;
            }
            case nameof(DownloadDataReceivedEvent):
            {
                var eventData = rabbitMqSerializer.Deserialize<DownloadDataReceivedEvent>(body);
                if (await TryRerouteGroupCallStreamFileAsync(eventData) || await TryThrottleAsync(eventData))
                {
                    return;
                }

                await ForwardRawAsync(body, nameof(DownloadDataReceivedEvent));
                return;
            }
        }

        var uploadEvent = TryDeserialize<UploadDataReceivedEvent>(body);
        if (uploadEvent is not null &&
            (await TryRejectUnsupportedUploadMediaAsync(uploadEvent) ||
             await TryRerouteGroupCallStreamFileAsync(uploadEvent) ||
             await TryThrottleAsync(uploadEvent)))
        {
            return;
        }

        if (uploadEvent is not null)
        {
            await ForwardRawAsync(body, nameof(UploadDataReceivedEvent));
            return;
        }

        var downloadEvent = TryDeserialize<DownloadDataReceivedEvent>(body);
        if (downloadEvent is not null && (await TryRerouteGroupCallStreamFileAsync(downloadEvent) || await TryThrottleAsync(downloadEvent)))
        {
            return;
        }

        if (downloadEvent is not null)
        {
            await ForwardRawAsync(body, nameof(DownloadDataReceivedEvent));
            return;
        }

        logger.LogWarning(
            "Forwarding unknown direct file-server queue message without reroute, routingKey: {RoutingKey}, bodyLength: {BodyLength}",
            routingKey,
            body.Length);
        await ForwardRawAsync(body, routingKey);
    }

    /// <summary>
    /// Rejects <c>messages.uploadMedia</c> calls carrying media types that cannot be pre-uploaded
    /// (such as <c>inputMediaPaidMedia</c> or <c>inputMediaDice</c>). The closed-source file-server
    /// otherwise silently responds with <c>messageMediaEmpty</c> instead of <c>400 MEDIA_INVALID</c>.
    /// </summary>
    private async Task<bool> TryRejectUnsupportedUploadMediaAsync(DataReceivedEvent eventData)
    {
        if (eventData.ObjectId != ObjectIdConsts.UploadMediaObjectId &&
            eventData.ObjectId != UploadMediaLayerNConstructorId)
        {
            return false;
        }

        IInputMedia? media = null;
        try
        {
            media = eventData.Data.ToTObject<IObject>() switch
            {
                MyTelegram.Schema.Messages.RequestUploadMedia latest => latest.Media,
                MyTelegram.Schema.Messages.LayerN.RequestUploadMedia legacy => legacy.Media,
                _ => null
            };
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to inspect messages.uploadMedia payload, reqMsgId: {ReqMsgId}", eventData.ReqMsgId);
            return false;
        }

        if (media is not (TInputMediaPaidMedia or TInputMediaDice))
        {
            return false;
        }

        var input = new RequestInput(eventData.ConnectionId, eventData.ConnectionType, eventData.RequestId, eventData.ObjectId,
            eventData.ReqMsgId, eventData.SeqNumber, eventData.UserId, eventData.AuthKeyId, eventData.PermAuthKeyId,
            eventData.Layer, eventData.Date, eventData.DeviceType, eventData.ClientIp, eventData.SessionId,
            eventData.AccessHashKeyId, eventData.InvokeAfterMsgId, eventData.DcId, eventData.TakeoutId);
        await objectMessageSender.SendMessageToPeerAsync(input.ToRequestInfo(), new TRpcResult
        {
            ReqMsgId = eventData.ReqMsgId,
            Result = new TRpcError { ErrorCode = 400, ErrorMessage = "MEDIA_INVALID" }
        });
        return true;
    }

    /// <summary>
    /// Answers a file part with <c>420 FLOOD_PREMIUM_WAIT_X</c> instead of forwarding it when an account
    /// without Premium is past its speed cap. This router is the only place that sees every part on its way
    /// to the closed file-server, which has no such limit of its own. A part refused here never reaches the
    /// file-server, and the client sends it again after X seconds, so nothing is lost or written twice.
    /// See https://corefork.telegram.org/api/files
    /// </summary>
    private async Task<bool> TryThrottleAsync(DataReceivedEvent eventData)
    {
        var transfer = GetTransfer(eventData);
        if (transfer == null)
        {
            return false;
        }

        int wait;
        try
        {
            wait = await speedLimiter.AcquireAsync(eventData.UserId, transfer.Value.Direction, transfer.Value.Bytes);
        }
        catch (Exception ex)
        {
            // The limit is a courtesy to Premium, never a reason to stall a transfer.
            logger.LogWarning(ex, "Failed to check the Premium speed limit, forwarding, reqMsgId: {ReqMsgId}", eventData.ReqMsgId);
            return false;
        }

        if (wait == 0)
        {
            return false;
        }

        logger.LogDebug(
            "Speed limit: {Direction} by user {UserId} told to wait {Wait}s, reqMsgId: {ReqMsgId}",
            transfer.Value.Direction,
            eventData.UserId,
            wait,
            eventData.ReqMsgId);

        var input = new RequestInput(eventData.ConnectionId, eventData.ConnectionType, eventData.RequestId, eventData.ObjectId,
            eventData.ReqMsgId, eventData.SeqNumber, eventData.UserId, eventData.AuthKeyId, eventData.PermAuthKeyId,
            eventData.Layer, eventData.Date, eventData.DeviceType, eventData.ClientIp, eventData.SessionId,
            eventData.AccessHashKeyId, eventData.InvokeAfterMsgId, eventData.DcId, eventData.TakeoutId);
        await objectMessageSender.SendMessageToPeerAsync(input.ToRequestInfo(), new TRpcResult
        {
            ReqMsgId = eventData.ReqMsgId,
            Result = new TRpcError { ErrorCode = FloodErrorCode, ErrorMessage = $"FLOOD_PREMIUM_WAIT_{wait}" }
        });
        return true;
    }

    /// <summary>The direction and size of a file part, or <c>null</c> for anything that is not one.</summary>
    private (FileTransferDirection Direction, long Bytes)? GetTransfer(DataReceivedEvent eventData)
    {
        switch (eventData.ObjectId)
        {
            case ObjectIdConsts.SaveFilePartObjectId:
            case ObjectIdConsts.SaveBigFilePartObjectId:
                // The part is nearly all of the request; parsing it would only copy it.
                return (FileTransferDirection.Upload, eventData.Data.Length);
            case ObjectIdConsts.GetFileObjectId:
            case ObjectIdConsts.GetFileObjectIdLayer143:
                try
                {
                    if (eventData.Data.ToTObject<IObject>() is RequestGetFile { Limit: > 0 } request)
                    {
                        return (FileTransferDirection.Download, Math.Min(request.Limit, MaxGetFileLimit));
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to read the limit of upload.getFile, reqMsgId: {ReqMsgId}", eventData.ReqMsgId);
                }

                return (FileTransferDirection.Download, MaxGetFileLimit);
            default:
                return null;
        }
    }

    private TEventData? TryDeserialize<TEventData>(ReadOnlyMemory<byte> body)
        where TEventData : class
    {
        try
        {
            return rabbitMqSerializer.Deserialize<TEventData>(body);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to deserialize direct file-server queue message as {Type}", typeof(TEventData).Name);
            return null;
        }
    }

    private async Task<bool> TryRerouteGroupCallStreamFileAsync(DataReceivedEvent eventData)
    {
        if (IsMessengerHandledUploadRpc(eventData.ObjectId))
        {
            await userAccessHashKeyCache.RememberAsync(eventData.UserId, eventData.AccessHashKeyId);
            logger.LogDebug(
                "Rerouting upload RPC 0x{ObjectId:x8} from direct file-server queue to messenger query lane, reqMsgId: {ReqMsgId}",
                eventData.ObjectId,
                eventData.ReqMsgId);
            await queryDataProcessor.ProcessAsync(
                new MessengerQueryDataReceivedEvent(eventData.ConnectionId, eventData.ConnectionType, eventData.RequestId, eventData.ObjectId,
                    eventData.UserId, eventData.ReqMsgId, eventData.SeqNumber, eventData.AuthKeyId, eventData.PermAuthKeyId,
                    eventData.Data, eventData.Layer, eventData.Date, eventData.DeviceType, eventData.ClientIp, eventData.SessionId, eventData.AccessHashKeyId,
                    eventData.InvokeAfterMsgId, eventData.DcId, eventData.TakeoutId));
            return true;
        }

        if (!IsGetFileObjectId(eventData.ObjectId))
        {
            return false;
        }

        var reason = GetRerouteReason(eventData);
        if (reason == null)
        {
            return false;
        }

        await userAccessHashKeyCache.RememberAsync(eventData.UserId, eventData.AccessHashKeyId);
        logger.LogInformation(
            "Rerouting upload.getFile from direct file-server queue to messenger query lane ({Reason}), reqMsgId: {ReqMsgId}",
            reason,
            eventData.ReqMsgId);
        await queryDataProcessor.ProcessAsync(
            new MessengerQueryDataReceivedEvent(eventData.ConnectionId, eventData.ConnectionType, eventData.RequestId, eventData.ObjectId,
                eventData.UserId, eventData.ReqMsgId, eventData.SeqNumber, eventData.AuthKeyId, eventData.PermAuthKeyId,
                eventData.Data, eventData.Layer, eventData.Date, eventData.DeviceType, eventData.ClientIp, eventData.SessionId, eventData.AccessHashKeyId,
                eventData.InvokeAfterMsgId, eventData.DcId, eventData.TakeoutId));
        return true;
    }

    /// <summary>
    /// Why this <c>upload.getFile</c> must be answered by the messenger instead of the file-server, or
    /// <c>null</c> to forward it as usual.
    ///
    /// <para>Two reasons. A group-call stream is served from here because the file-server knows nothing
    /// about it. And a request whose <c>file_reference</c> this server did not issue has to be refused with
    /// <c>FILE_REFERENCE_*</c>, which the file-server would never do — it ignores the field — leaving the
    /// client with media it can neither download nor repair. Only the failures are diverted: a valid
    /// request still goes straight to the file-server, because this repository cannot serve stored
    /// documents at all. See https://corefork.telegram.org/api/file-references</para>
    /// </summary>
    private string? GetRerouteReason(DataReceivedEvent eventData)
    {
        RequestGetFile? request = null;
        try
        {
            request = eventData.Data.ToTObject<IObject>() as RequestGetFile;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Failed to parse upload.getFile while checking direct file-server queue reroute, reqMsgId: {ReqMsgId}",
                eventData.ReqMsgId);
        }

        if (request == null)
        {
            if (ContainsConstructorId(eventData.Data.Span, InputGroupCallStreamConstructorId))
            {
                return "inputGroupCallStream";
            }

            return ContainsConstructorId(eventData.Data.Span, InputTakeoutFileLocationConstructorId)
                ? "inputTakeoutFileLocation"
                : null;
        }

        if (request.Location is TInputGroupCallStream)
        {
            return "inputGroupCallStream";
        }

        if (request.Location is TInputTakeoutFileLocation)
        {
            return "inputTakeoutFileLocation";
        }

        var state = request.Location switch
        {
            TInputDocumentFileLocation document => fileReferenceHelper.Validate(document.FileReference.Span,
                AccessHashType.Document, document.Id),
            TInputPhotoFileLocation photo => fileReferenceHelper.Validate(photo.FileReference.Span,
                AccessHashType.Photo, photo.Id),
            _ => FileReferenceState.Valid
        };

        if (state == FileReferenceState.Valid)
        {
            return null;
        }

        if (fileReferenceHelper.Mode != FileReferenceMode.Enforce)
        {
            logger.LogWarning(
                "upload.getFile carries a file_reference that would have been refused: state={State}, reqMsgId={ReqMsgId}. Forwarded to the file-server because file references are not enforced.",
                state,
                eventData.ReqMsgId);
            return null;
        }

        return $"file_reference {state}";
    }

    private static bool IsGetFileObjectId(uint objectId)
    {
        return objectId is ObjectIdConsts.GetFileObjectId or ObjectIdConsts.GetFileObjectIdLayer143;
    }

    private static bool ContainsConstructorId(ReadOnlySpan<byte> data, uint constructorId)
    {
        var bytes = BitConverter.GetBytes(constructorId);
        for (var i = 0; i <= data.Length - bytes.Length; i++)
        {
            if (data.Slice(i, bytes.Length).SequenceEqual(bytes))
            {
                return true;
            }
        }

        return false;
    }

    private async Task EnsureTopologyAsync(CancellationToken cancellationToken)
    {
        await _topologyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureTopologyCoreAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _topologyReady, 1);
        }
        finally
        {
            _topologyLock.Release();
        }
    }

    private async Task EnsureTopologyCoreAsync(CancellationToken cancellationToken)
    {
        if (_connection is null || !_connection.IsOpen)
        {
            Volatile.Write(ref _topologyReady, 0);
            var options = rabbitMqOptions.CurrentValue;
            var factory = new ConnectionFactory
            {
                HostName = options.HostName,
                Port = options.Port,
                UserName = options.UserName,
                Password = options.Password,
                AutomaticRecoveryEnabled = true
            };

            while (_publishChannels.TryTake(out var stale))
            {
                stale.Dispose();
            }

            _topologyChannel?.Dispose();
            _topologyChannel = null;
            _connection?.Dispose();
            _connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            _connection.ConnectionShutdownAsync += (_, _) =>
            {
                Volatile.Write(ref _topologyReady, 0);
                return Task.CompletedTask;
            };
        }

        if (_topologyChannel is null || !_topologyChannel.IsOpen)
        {
            _topologyChannel?.Dispose();
            _topologyChannel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var ch = _topologyChannel;
        await ch.ExchangeDeclareAsync(
            exchange: SourceExchange,
            type: "direct",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await ch.ExchangeDeclareAsync(
            exchange: FileDownloadIngressExchange,
            type: "direct",
            durable: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await ch.ExchangeDeclareAsync(
            exchange: FileServerExchange,
            type: "direct",
            durable: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await ch.QueueDeclareAsync(
            queue: QueryServerQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await ch.QueueDeclareAsync(
            queue: DirectFileServerQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await ch.QueueDeclareAsync(
            queue: FileServerQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var routingKey in RoutedKeys)
        {
            await ch.QueueBindAsync(
                queue: QueryServerQueue,
                exchange: FileDownloadIngressExchange,
                routingKey: routingKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await ch.QueueBindAsync(
                queue: FileServerQueue,
                exchange: FileServerExchange,
                routingKey: routingKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await ch.QueueUnbindAsync(
                queue: DirectFileServerQueue,
                exchange: FileServerExchange,
                routingKey: routingKey,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await ch.QueueUnbindAsync(
                queue: FileServerQueue,
                exchange: FileDownloadIngressExchange,
                routingKey: routingKey,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await ch.QueueUnbindAsync(
                queue: FileServerQueue,
                exchange: SourceExchange,
                routingKey: routingKey,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
