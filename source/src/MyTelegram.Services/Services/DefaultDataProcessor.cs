using MyTelegram.Services.Extensions;
using System.Diagnostics;

namespace MyTelegram.Services.Services;

public class DefaultDataProcessor<TData>(
    IHandlerHelper handlerHelper,
    IObjectMessageSender objectMessageSender,
    ILogger<DefaultDataProcessor<TData>> logger,
    IExceptionProcessor exceptionProcessor,
    IRequestHelper requestHelper,
    IInvokeAfterMsgProcessor invokeAfterMsgProcessor,
    // Injected as a collection so hosts that serve requests without the messenger services
    // registered (which is where the validator lives) still resolve this processor.
    IEnumerable<IFromMessageContextValidator>? fromMessageContextValidators = null,
    IRpcAnswerStore? rpcAnswerStore = null,
    IRpcSessionGuard? sessionGuard = null,
    IRpcFloodLimiter? floodLimiter = null)
    : IDataProcessor<TData>
    where TData : DataReceivedEvent
{
    public virtual async Task ProcessAsync(TData obj, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        IObject? data = null;
        IObjectHandler? handler = null;
        var req = GetRequestInput(obj);
        var acquiredRequestCheck = false;
        var isDuplicateRequest = false;
        try
        {
            if (!handlerHelper.TryGetHandler(obj.ObjectId, out handler))
            {
                try
                {
                    data = GetData(obj);
                }
                catch
                {
                    // Unknown constructor may not be deserializable; fall through to NotImplementedException.
                }

                throw new NotImplementedException($"Unsupported request: {obj.ObjectId:x8}");
            }

            data = GetData(obj);

            // Never touch account-scoped state or resolve cited messages before ownership checks.
            var active = sessionGuard != null && await sessionGuard.ValidateSessionAsync(req, data);

            if (BotMethodPolicy.IsForbiddenForBot(req.UserId, data))
            {
                RpcErrors.RpcErrors400.BotMethodInvalid.ThrowRpcError();
            }

            if (req.InvokeAfterMsgId != 0 &&
                handlerHelper.TryGetHandler(ObjectIdConsts.InvokeAfterMsgId, out var invokeAfterHandler))
            {
                var invokeAfterMsg = new RequestInvokeAfterMsg
                {
                    MsgId = req.InvokeAfterMsgId,
                    Query = data
                };
                data = invokeAfterMsg;
                req.ObjectId = ObjectIdConsts.InvokeAfterMsgId;
                handler = invokeAfterHandler;
            }

            bool needToCheckRequest = handler is IDistinctObjectHandler ||
                                      ObjectIdConsts.CommandServerHandlers.ContainsKey(req.ObjectId);

            if (!needToCheckRequest && data is IHasSubQuery subQuery)
            {
                // Recurses to the innermost query so any depth of invoke* nesting is unwrapped.
                // The old two-level walk let a triple-nested wrapper (e.g.
                // invokeWithoutUpdates(invokeWithReCaptcha(invokeWithBusinessConnection(...))))
                // skip the replay/dedup gate on state-changing commands.
                needToCheckRequest =
                    ObjectIdConsts.CommandServerHandlers.ContainsKey(subQuery.GetObjectId());
            }

            if (needToCheckRequest)
            {
                if (!await requestHelper.CheckRequestAsync(req))
                {
                    isDuplicateRequest = true;
                    return;
                }

                acquiredRequestCheck = true;
            }

            // A duplicate must not replace the original cached answer with Running.
            if (rpcAnswerStore != null && req.ReqMsgId != 0)
                await rpcAnswerStore.MarkRunningAsync(req.AuthKeyId, req.ReqMsgId);

            if (active && floodLimiter != null)
                await floodLimiter.CheckAsync(req.UserId, data);

            // The input*FromMessage constructors replace an access hash with a cited message
            // context, so they are the one input the access-hash check cannot cover. Proving
            // the context here means no handler can accept one unproven.
            // See https://corefork.telegram.org/api/min
            foreach (var validator in fromMessageContextValidators ?? [])
            {
                await validator.ValidateAsync(req, data);
            }

            var handlerName = handler.GetType().Name;
            // Updates.getDifference and langpack.getDifference use the same handler name
            if (req.ObjectId == 0xcd984aa5)
            {
                handlerName = $"{handlerName}(langpack)";
            }

            if (data is IHasSubQuery)
            {
                handlerName = handlerHelper.GetHandlerFullName(data);
            }

            var r = await handler.HandleAsync(req, data);
            sw.Stop();

            logger.UserRequestHandled(
                obj.UserId,
                req.ReqMsgId,
                handlerName,
                obj.DeviceType,
                obj.Layer,
                sw.Elapsed.TotalMilliseconds
            );

            if (logger.IsEnabled(LogLevel.Debug) && !SensitiveRpc.ContainsSecrets(data))
            {
                logger.LogDebug(
                    "User {UserId} {Handler} {DeviceType}[{Layer}] {ElapsedMs}ms. [{@Input}] Request data: {@Request}, Response: {@Response}",
                    obj.UserId,
                    handlerName,
                    obj.DeviceType,
                    obj.Layer,
                    sw.Elapsed.TotalMilliseconds,
                    req,
                    data,
                    r
                );
            }

            if (r != null!)
            {
                await SendMessageToPeerAsync(req.ToRequestInfo(), r);
            }
        }
        catch (Exception ex)
        {
            if (acquiredRequestCheck)
            {
                requestHelper.ReleaseRequest(req);
            }

            await exceptionProcessor.HandleExceptionAsync(ex, req, data,
                handler?.GetType().Name);
        }
        finally
        {
            if (!isDuplicateRequest)
            {
                await invokeAfterMsgProcessor.AddCompletedReqMsgIdAsync(obj.ReqMsgId);
            }

            if (obj is IMayHaveMemoryOwner mayHaveMemoryOwner)
            {
                mayHaveMemoryOwner.MemoryOwner?.Dispose();
            }
        }
    }

    protected virtual IObject GetData(TData obj)
    {
        return obj.Data.ToTObject<IObject>();
    }

    protected virtual IRequestInput GetRequestInput(TData obj)
    {
        var req = new RequestInput(
            obj.ConnectionId,
            obj.ConnectionType,
            RequestIdHelper.ForMessage(obj.RequestId, obj.ReqMsgId),
            obj.ObjectId,
            obj.ReqMsgId,
            obj.SeqNumber,
            obj.UserId,
            obj.AuthKeyId,
            obj.PermAuthKeyId,
            obj.Layer,
            obj.Date,
            obj.DeviceType,
            obj.ClientIp,
            obj.SessionId,
            obj.AccessHashKeyId,
            obj.InvokeAfterMsgId,
            obj.DcId,
            obj.TakeoutId
        );

        return req;
    }

    protected virtual Task SendMessageToPeerAsync(RequestInfo requestInfo,
        IObject data)
    {
        return objectMessageSender.SendMessageToPeerAsync(requestInfo, data);
    }
}