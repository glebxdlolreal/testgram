namespace MyTelegram.Messenger.Handlers.LatestLayer.LayerN;

/// <summary>
/// Initialize connection (legacy LayerN constructor <c>initConnection#785188b8</c>).
/// Forwards to <see cref="MyTelegram.Messenger.Handlers.InitConnectionHandler"/> (<c>0xc1cd5ea9</c>)
/// through <see cref="MyTelegram.Converters.Requests.LayerN.InitConnectionConverter"/>.
/// <para><c>See <a href="https://corefork.telegram.org/method/initConnection"/></c></para>
/// </summary>
internal sealed class InitConnectionHandler(
    IHandlerHelper handlerHelper,
    IRequestConverter<MyTelegram.Schema.LayerN.RequestInitConnection,
        MyTelegram.Schema.RequestInitConnection> dataConverter)
    : ForwardRequestToNewHandler<
        MyTelegram.Schema.LayerN.RequestInitConnection,
        MyTelegram.Schema.RequestInitConnection
    >(handlerHelper, dataConverter)
{
}
