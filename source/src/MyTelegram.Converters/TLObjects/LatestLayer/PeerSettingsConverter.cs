namespace MyTelegram.Converters.TLObjects.LatestLayer;

internal sealed class PeerSettingsConverter(IObjectMapper objectMapper, IPeerHelper peerHelper)
    : IPeerSettingsConverter, ITransientDependency
{
    public int Layer => Layers.LayerLatest;

    public IPeerSettings ToPeerSettings(long selfUserId, long targetUserId, IPeerSettingsReadModel? readModel,
        ContactType? contactType)
    {
        if (targetUserId == MyTelegramConsts.NotificationServiceUserId || selfUserId == targetUserId ||
            peerHelper.IsBotUser(targetUserId))
        {
            return new TPeerSettings();
        }

        var isContact = contactType == ContactType.Mutual || contactType == ContactType.TargetUserIsMyContact;

        var settings = new TPeerSettings();

        if (readModel == null)
        {
            settings.AddContact = !isContact;

            return settings;
        }

        if (readModel.PeerSettings != null)
        {
            settings = objectMapper.Map<PeerSettings, TPeerSettings>(readModel.PeerSettings);

            if (!readModel.HiddenPeerSettingsBar && !isContact && !settings.AddContact)
            {
                settings.AddContact = true;
            }
        }
        else
        {
            settings.AddContact = !readModel.HiddenPeerSettingsBar && !isContact;
        }

        return settings;
    }
}