namespace MyTelegram;

/// <summary>RPC errors documented for bot widget media methods.</summary>
public static class WidgetExtraRpcErrors
{
    public static readonly RpcError InputMediaWidgetTooLarge = new(400, "INPUT_MEDIA_WIDGET_TOO_LARGE");
    public static readonly RpcError InputMediaWidgetHtmlInvalid = new(400, "INPUT_MEDIA_WIDGET_HTML_INVALID");
    public static readonly RpcError InputMediaWidgetDataTooLarge = new(400, "INPUT_MEDIA_WIDGET_DATA_TOO_LARGE");
    public static readonly RpcError InputMediaWidgetDataInvalid = new(400, "INPUT_MEDIA_WIDGET_DATA_INVALID");
    public static readonly RpcError WidgetIdInvalid = new(400, "WIDGET_ID_INVALID");
}
