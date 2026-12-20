using EventFlow.Exceptions;

namespace MyTelegram.Services.Services;

public class ExceptionProcessor(
    ILogger<ExceptionProcessor> logger,
    IObjectMessageSender objectMessageSender,
    IEventBus eventBus)
    : IExceptionProcessor, ITransientDependency
{
    public Task HandleExceptionAsync(Exception ex, IRequestInput input, IObject? requestData, string? handlerName)
    {
        LogException(ex, input, requestData, handlerName);
        return ProcessExceptionCoreAsync(ex, input.UserId, input);
    }

    private void LogException(Exception ex, IRequestInput input, IObject? requestData, string? handlerName)
    {
        // Sign-in errors can carry phone codes, API hashes and login tokens, including in wrappers.
        var inner = requestData;
        while (inner is IHasSubQuery wrapper)
            inner = wrapper.Query;
        if (inner?.GetType().Namespace == typeof(MyTelegram.Schema.Auth.RequestSignIn).Namespace)
            requestData = null;

        switch (ex)
        {
            case DuplicateOperationException:
                logger.LogDebug(
                    "Duplicate request ignored, handler: {HandlerName}, userId: {UserId}, reqMsgId: {ReqMsgId}",
                    handlerName,
                    input.UserId,
                    input.ReqMsgId);
                return;
            case NotImplementedException:
                logger.LogWarning(
                    "Unsupported request, requestType: {RequestType}, handler: {HandlerName}, userId: {UserId}, reqMsgId: {ReqMsgId}, message: {Message}, requestData: {@RequestData}",
                    requestData?.GetType().Name,
                    handlerName,
                    input.UserId,
                    input.ReqMsgId,
                    ex.Message,
                    requestData);
                return;
        }

        var rpcError = FindRpcError(ex);
        if (rpcError is { ErrorCode: 420 } flood)
        {
            logger.LogDebug("RPC flood control: {HandlerName}, {ErrorMessage}", handlerName, flood.Message);
            return;
        }
        if (rpcError is { ErrorCode: < MyTelegramConsts.InternalErrorCode } clientError)
        {
            logger.LogWarning(
                "Process request returned RPC error, handler: {HandlerName}, userId: {UserId}, errorCode: {ErrorCode}, errorMessage: {ErrorMessage}, requestInput: {@RequestInput}, requestData: {@RequestData}",
                handlerName,
                input.UserId,
                clientError.ErrorCode,
                clientError.Message,
                input,
                requestData
            );
            return;
        }

        logger.LogError(ex,
            "Process request failed, handler: {HandlerName}, userId: {UserId}, requestInput: {@RequestInput}, requestData: {@RequestData}",
            handlerName,
            input.UserId,
            input,
            requestData
        );
    }

    private static RpcError? FindRpcError(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is RpcException rpcException)
            {
                return rpcException.RpcError;
            }
        }

        return null;
    }

    private async Task ProcessExceptionCoreAsync(Exception ex, long userId, IRequestInput input)
    {
        try
        {
            string errorMessage;
            int errorCode;
            switch (ex)
            {
                case DuplicateOperationException:
                    var eventData = new DuplicateCommandEvent(input.PermAuthKeyId, userId, input.ReqMsgId);
                    await eventBus.PublishAsync(eventData);
                    return;
                case NotImplementedException:
                    errorCode = MyTelegramConsts.InternalErrorCode;
                    errorMessage = "API NotImplemented";
                    break;

                case RpcException rpcException:
                    errorCode = rpcException.RpcError.ErrorCode;
                    errorMessage = rpcException.RpcError.Message;
                    break;

                case DomainError domainError:
                    errorCode = MyTelegramConsts.InternalErrorCode;
                    errorMessage = domainError.Message;
                    break;

                case SagaPublishException sagaPublishException:
                    if (sagaPublishException.InnerException is CommandException { InnerException: RpcException subInnerException })
                    {
                        errorCode = subInnerException.RpcError.ErrorCode;
                        errorMessage = subInnerException.RpcError.Message;
                    }
                    else
                    {
                        errorCode = MyTelegramConsts.InternalErrorCode;
                        errorMessage = MyTelegramConsts.InternalErrorMessage;
                    }
                    break;

                default:
                    errorCode = MyTelegramConsts.InternalErrorCode;
                    errorMessage = MyTelegramConsts.InternalErrorMessage;
                    break;
            }

            var rpcError = new TRpcError { ErrorCode = errorCode, ErrorMessage = errorMessage };
            var rpcResult = new TRpcResult { ReqMsgId = input.ReqMsgId, Result = rpcError };

            await objectMessageSender.SendMessageToPeerAsync(input.ToRequestInfo(), rpcResult);
        }
        catch (Exception ex2)
        {
            logger.LogError(ex2,
                "Failed to send RPC error response, userId: {UserId}, reqMsgId: {ReqMsgId}, authKeyId: {AuthKeyId}",
                userId,
                input.ReqMsgId,
                input.AuthKeyId);
        }
    }
}