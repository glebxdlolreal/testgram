namespace MyTelegram.Messenger.Converters.ConverterServices;

public class ChatInviteExportedConverterService(ILayeredService<IChatInviteExportedConverter> chatInviteExportedLayeredService,
    IChatInviteLinkHelper chatInviteLinkHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options) : IChatInviteExportedConverterService, ITransientDependency
{
    public TChatInviteExported ToExportedChatInvite(IChatInviteReadModel readModel)
    {
        var exportedChatInvite = chatInviteExportedLayeredService.GetConverter(Layers.LayerLatest).ToExportedChatInvite(readModel);
        exportedChatInvite.Link = chatInviteLinkHelper.GetFullLink(options.CurrentValue.JoinChatDomain, readModel.Link);

        return exportedChatInvite;
    }

    public TChatInviteExported ToExportedChatInvite(ChatInviteCreatedEvent source)
    {
        var exportedChatInvite = chatInviteExportedLayeredService.GetConverter(Layers.LayerLatest).ToExportedChatInvite(source);
        exportedChatInvite.Link = chatInviteLinkHelper.GetFullLink(options.CurrentValue.JoinChatDomain, source.Hash);

        return exportedChatInvite;
    }

    public TChatInviteExported ToExportedChatInvite(ChatInviteEditedEvent source, string link)
    {
        var exportedChatInvite = chatInviteExportedLayeredService.GetConverter(Layers.LayerLatest).ToExportedChatInvite(source);
        exportedChatInvite.Link = chatInviteLinkHelper.GetFullLink(options.CurrentValue.JoinChatDomain, link);

        return exportedChatInvite;
    }
}