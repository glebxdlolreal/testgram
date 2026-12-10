using MyTelegram.Schema.Updates;

namespace MyTelegram.Messenger.Converters.ConverterServices;

public class DialogConverterService(
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IMessageConverterService messageConverterService,
    ILayeredService<IDraftMessageConverter> draftMessageLayeredService,
    ILayeredService<IPeerNotifySettingsConverter> peerNotifySettingsLayeredService,
    ILayeredService<IDialogConverter> dialogLayeredService) : IDialogConverterService, ITransientDependency
{
    public IDialogs ToDialogs(IRequestWithAccessHashKeyId request, GetDialogOutput output)
    {
        var dialogs = new List<IDialog>();
        var channels = output.ChannelList.ToDictionary(k => k.ChannelId);
        foreach (var dialogReadModel in output.DialogList)
        {
            IChannelReadModel? channelReadModel = null;
            if (dialogReadModel.ToPeerType == PeerType.Channel)
            {
                if (!channels.TryGetValue(dialogReadModel.ToPeerId, out channelReadModel) || channelReadModel.IsDeleted)
                {
                    continue;
                }
            }

            var dialog = ToDialog(dialogReadModel, channelReadModel);
            if (dialog is TDialog tDialog &&
                dialogReadModel.ToPeerType == PeerType.Channel &&
                output.ChannelPtsByChannelId != null &&
                output.ChannelPtsByChannelId.TryGetValue(dialogReadModel.ToPeerId, out var latestChannelPts) &&
                latestChannelPts > (tDialog.Pts ?? 0))
            {
                tDialog.Pts = latestChannelPts;
            }

            dialogs.Add(dialog);
        }

        var users = userConverterService.ToUserList(request, output.UserList, output.PhotoList, output.ContactList,
            output.PrivacyList);
        var channelList = chatConverterService.ToChannelList(request,
            output.ChannelList,
            output.PhotoList,
            output.ChannelMemberList
        );
        var allMessages = output.MessageList.ToList();
        foreach (var channel in channelList)
        {
            if (channel is TChannelForbidden channelForbidden)
            {
                allMessages.RemoveAll(p => p.ToPeerId == channelForbidden.Id);
            }
        }

        var messages = messageConverterService
            .ToMessageList(output.SelfUserId, allMessages, output.PollList, output.ChosenPollOptions, output.UserReactionList);

        var totalCount = Math.Max(output.TotalCount ?? dialogs.Count, dialogs.Count);
        var isSlice = dialogs.Count > 0 &&
                      (totalCount > dialogs.Count ||
                       (output.TotalCount == null && dialogs.Count == output.Limit));
        if (isSlice)
        {
            return new TDialogsSlice
            {
                Chats = [.. channelList],
                Dialogs = [.. dialogs],
                Messages = [.. messages],
                Users = [.. users],
                Count = totalCount
            };
        }
        return new TDialogs
        {
            Chats = [.. channelList],
            Dialogs = [.. dialogs],
            Messages = [.. messages],
            Users = [.. users],
        };
    }

    public IPeerDialogs ToPeerDialogs(IRequestWithAccessHashKeyId request, GetDialogOutput output)
    {
        var dialogs = ToDialogs(request, output);
        var pts = output.PtsReadModel?.Pts ?? 0;
        if (output.CachedPts > pts)
        {
            pts = output.CachedPts;
        }
        return dialogs switch
        {
            TDialogs dialogs1 => new TPeerDialogs
            {
                Chats = dialogs1.Chats,
                Dialogs = dialogs1.Dialogs,
                Messages = dialogs1.Messages,
                Users = dialogs1.Users,
                State = new TState
                {
                    Pts = pts,
                    Date = DateTime.UtcNow.ToTimestamp(),
                    Qts = output.PtsReadModel?.Qts ?? 0,
                    UnreadCount = output.PtsReadModel?.UnreadCount ?? 0
                }
            },
            TDialogsSlice dialogsSlice => new TPeerDialogs
            {
                Chats = dialogsSlice.Chats,
                Dialogs = dialogsSlice.Dialogs,
                Messages = dialogsSlice.Messages,
                Users = dialogsSlice.Users,
                State = new TState
                {
                    Pts = pts,
                    Date = DateTime.UtcNow.ToTimestamp(),
                    Qts = output.PtsReadModel?.Qts ?? 0,
                    UnreadCount = output.PtsReadModel?.UnreadCount ?? 0
                }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(output))
        };
    }

    private IDialog ToDialog(IDialogReadModel dialogReadModel,
        IChannelReadModel? channelReadModel)
    {
        var peerNotifySettings = peerNotifySettingsLayeredService.GetConverter(Layers.LayerLatest)
            .ToPeerNotifySettings(dialogReadModel.NotifySettings ?? PeerNotifySettings.DefaultSettings);
        var dialog = dialogLayeredService.GetConverter(Layers.LayerLatest).ToDialog(dialogReadModel, channelReadModel, peerNotifySettings);

        if (dialogReadModel.Draft != null)
        {
            if (dialog is TDialog tDialog)
            {
                var draftMessage = draftMessageLayeredService.GetConverter(Layers.LayerLatest).ToDraftMessage(dialogReadModel.Draft);
                tDialog.Draft = draftMessage;
            }
        }

        return dialog;
    }
}