using System.Buffers.Binary;

namespace MyTelegram.Services.Services;

public class SessionMessageDataProcessor(
    IEventBus eventBus,
    IGZipHelper gZipHelper,
    IRpcAnswerStore? rpcAnswerStore = null,
    ILogger<SessionMessageDataProcessor>? logger = null) : IDataProcessor<ISessionMessage>
{
    private const int RpcResultGzipThresholdBytes = 500;
    private const int PushUpdateGzipThresholdBytes = 1024;

    public async Task ProcessAsync(ISessionMessage data, CancellationToken cancellationToken = default)
    {
        try
        {
            switch (data)
            {
                case DataResultResponseReceivedEvent dataResultResponseReceivedEvent:
                    await ProcessDataResultAsync(dataResultResponseReceivedEvent).ConfigureAwait(false);
                    break;

                case DataResultResponseWithUserIdReceivedEvent dataResultResponseWithUserIdReceivedEvent:
                    if (rpcAnswerStore != null && dataResultResponseWithUserIdReceivedEvent.ReqMsgId != 0)
                    {
                        var shouldSend = await rpcAnswerStore.SaveAnswerAsync(
                            dataResultResponseWithUserIdReceivedEvent.AuthKeyId,
                            dataResultResponseWithUserIdReceivedEvent.ReqMsgId,
                            dataResultResponseWithUserIdReceivedEvent.ReqMsgId,
                            0,
                            dataResultResponseWithUserIdReceivedEvent.Data).ConfigureAwait(false);
                        if (!shouldSend)
                        {
                            break;
                        }
                    }

                    await eventBus.PublishAsync(dataResultResponseWithUserIdReceivedEvent).ConfigureAwait(false);
                    break;

                case FileDataResultResponseReceivedEvent fileDataResultResponseReceivedEvent:
                    await eventBus.PublishAsync(fileDataResultResponseReceivedEvent).ConfigureAwait(false);
                    break;

                case LayeredAuthKeyIdMessageCreatedIntegrationEvent layeredAuthKeyIdMessageCreatedIntegrationEvent:
                    if (NoUpdatesContext.MatchesAuthKey(layeredAuthKeyIdMessageCreatedIntegrationEvent.AuthKeyId))
                    {
                        break;
                    }

                    await eventBus.PublishAsync(layeredAuthKeyIdMessageCreatedIntegrationEvent with
                    {
                        Data = CompressIfLargePush(layeredAuthKeyIdMessageCreatedIntegrationEvent.Data)
                    }).ConfigureAwait(false);
                    break;

                case LayeredPushMessageCreatedIntegrationEvent layeredPushMessageCreatedIntegrationEvent:
                    if (NoUpdatesContext.IsSuppressed)
                    {
                        if (NoUpdatesContext.SuppressedPermAuthKeyId == 0 && NoUpdatesContext.SuppressedTempAuthKeyId == 0)
                        {
                            break;
                        }

                        if (layeredPushMessageCreatedIntegrationEvent.OnlySendToThisAuthKeyId.HasValue
                            && NoUpdatesContext.MatchesAuthKey(layeredPushMessageCreatedIntegrationEvent.OnlySendToThisAuthKeyId.Value))
                        {
                            break;
                        }

                        if (!layeredPushMessageCreatedIntegrationEvent.ExcludeAuthKeyId.HasValue
                            && NoUpdatesContext.SuppressedPermAuthKeyId != 0)
                        {
                            layeredPushMessageCreatedIntegrationEvent = layeredPushMessageCreatedIntegrationEvent with
                            {
                                ExcludeAuthKeyId = NoUpdatesContext.SuppressedPermAuthKeyId
                            };
                        }
                    }

                    await eventBus.PublishAsync(layeredPushMessageCreatedIntegrationEvent with
                    {
                        Data = CompressIfLargePush(layeredPushMessageCreatedIntegrationEvent.Data)
                    }).ConfigureAwait(false);
                    break;

                case PushMessageToPeerEvent pushMessageToPeerEvent:
                    if (NoUpdatesContext.IsSuppressed)
                    {
                        if (NoUpdatesContext.SuppressedPermAuthKeyId == 0 && NoUpdatesContext.SuppressedTempAuthKeyId == 0)
                        {
                            break;
                        }

                        if (pushMessageToPeerEvent.ExcludeAuthKeyId == 0
                            && NoUpdatesContext.SuppressedPermAuthKeyId != 0)
                        {
                            pushMessageToPeerEvent = pushMessageToPeerEvent with
                            {
                                ExcludeAuthKeyId = NoUpdatesContext.SuppressedPermAuthKeyId
                            };
                        }
                    }

                    await eventBus.PublishAsync(pushMessageToPeerEvent with
                    {
                        Data = CompressIfLargePush(pushMessageToPeerEvent.Data)
                    }).ConfigureAwait(false);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(data));
            }
        }
        finally
        {
            data.MemoryOwner?.Dispose();
        }
    }

    private async Task ProcessDataResultAsync(DataResultResponseReceivedEvent evt)
    {
        if (evt.DataObject is TRpcResult rpcResult)
        {
            using var writer = new ArrayPoolBufferWriter<byte>();
            if (!TrySerializeRpcResult(rpcResult, writer))
            {
                await PublishInternalErrorAsync(evt, rpcResult.ReqMsgId).ConfigureAwait(false);
                return;
            }

            ReadOnlyMemory<byte> payloadBytes;

            if (writer.WrittenCount > RpcResultGzipThresholdBytes)
            {
                using var writer2 = new ArrayPoolBufferWriter<byte>();
                rpcResult.Result.Serialize(writer2);
                using var writer3 = new ArrayPoolBufferWriter<byte>();
                gZipHelper.Compress(writer2.WrittenSpan, writer3);
                rpcResult.Result = new TGzipPacked
                {
                    PackedData = writer3.WrittenMemory
                };
                using var writer4 = new ArrayPoolBufferWriter<byte>();
                rpcResult.Serialize(writer4);
                payloadBytes = writer4.WrittenMemory.ToArray();
            }
            else
            {
                payloadBytes = writer.WrittenMemory.ToArray();
            }

            if (rpcAnswerStore != null && evt.ReqMsgId != 0)
            {
                var shouldSend = await rpcAnswerStore.SaveAnswerAsync(
                    evt.TempAuthKeyId,
                    evt.ReqMsgId,
                    evt.ReqMsgId,
                    0,
                    payloadBytes).ConfigureAwait(false);
                if (!shouldSend)
                {
                    return;
                }
            }

            await eventBus.PublishAsync(evt with
            {
                DataObject = null,
                Data = payloadBytes
            }).ConfigureAwait(false);
            return;
        }

        if (evt.DataObject != null)
        {
            using var writer = new ArrayPoolBufferWriter<byte>();
            evt.DataObject.Serialize(writer);
            var payloadBytes = writer.WrittenMemory.ToArray();
            await eventBus.PublishAsync(evt with
            {
                DataObject = null,
                Data = payloadBytes
            }).ConfigureAwait(false);
            return;
        }

        // Pre-serialized payload (e.g. re-sent cached response from msg_resend_req).
        if (!evt.Data.IsEmpty)
        {
            await eventBus.PublishAsync(evt).ConfigureAwait(false);
        }
    }

    private bool TrySerializeRpcResult(TRpcResult rpcResult, ArrayPoolBufferWriter<byte> writer)
    {
        try
        {
            rpcResult.Serialize(writer);
            return true;
        }
        catch (Exception ex)
        {
            // A result that cannot be serialized (for example a required string that is null) must not leave the
            // client waiting for an answer that never comes.
            logger?.LogError(
                ex,
                "Failed to serialize rpc_result, reqMsgId: {ReqMsgId}, resultType: {ResultType}",
                rpcResult.ReqMsgId,
                rpcResult.Result?.GetType().Name);
            return false;
        }
    }

    private async Task PublishInternalErrorAsync(DataResultResponseReceivedEvent response, long reqMsgId)
    {
        using var writer = new ArrayPoolBufferWriter<byte>();
        new TRpcResult
        {
            ReqMsgId = reqMsgId,
            Result = new TRpcError
            {
                ErrorCode = MyTelegramConsts.InternalErrorCode,
                ErrorMessage = MyTelegramConsts.InternalErrorMessage
            }
        }.Serialize(writer);

        var payloadBytes = writer.WrittenMemory.ToArray();

        if (rpcAnswerStore != null && response.ReqMsgId != 0)
        {
            var shouldSend = await rpcAnswerStore.SaveAnswerAsync(
                response.TempAuthKeyId,
                response.ReqMsgId,
                response.ReqMsgId,
                0,
                payloadBytes).ConfigureAwait(false);
            if (!shouldSend)
            {
                return;
            }
        }

        await eventBus.PublishAsync(response with
        {
            DataObject = null,
            Data = payloadBytes
        }).ConfigureAwait(false);
    }

    internal ReadOnlyMemory<byte> CompressIfLargePush(ReadOnlyMemory<byte> data)
    {
        if (data.Length <= PushUpdateGzipThresholdBytes)
        {
            return data;
        }

        // Avoid double-wrapping already gzip_packed payloads.
        if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data.Span) == ObjectIdConsts.GzipPackedId)
        {
            return data;
        }

        using var compressedWriter = new ArrayPoolBufferWriter<byte>();
        gZipHelper.Compress(data.Span, compressedWriter);
        var packed = new TGzipPacked { PackedData = compressedWriter.WrittenMemory };
        using var packedWriter = new ArrayPoolBufferWriter<byte>();
        packed.Serialize(packedWriter);

        return packedWriter.WrittenCount < data.Length
            ? packedWriter.WrittenMemory.ToArray()
            : data;
    }
}
