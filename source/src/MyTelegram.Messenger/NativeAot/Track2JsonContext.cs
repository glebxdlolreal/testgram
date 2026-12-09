using System.Text.Json.Serialization;

namespace MyTelegram.Messenger.NativeAot;

#if !DEBUG
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Channel.ChannelCreatorChangedEvent))]
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Channel.ChannelStickerSetUpdatedEvent))]
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Channel.ChannelConvertedToGigagroupEvent))]
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Channel.ChannelForumToggledEvent))]
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Channel.ChannelJoinToSendUpdatedEvent))]
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Channel.ChannelTtlPeriodUpdatedEvent))]
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Dialog.DialogViewForumAsMessagesChangedEvent))]
[JsonSerializable(typeof(MyTelegram.Domain.Aggregates.Dialog.DialogTtlPeriodUpdatedEvent))]
#endif
public partial class MyMessengerJsonContext
{
}
