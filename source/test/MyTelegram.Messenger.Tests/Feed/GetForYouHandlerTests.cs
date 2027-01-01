using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class GetForYouHandlerTests
{
    [Fact]
    public void Missing_converted_message_skips_only_its_group()
    {
        var selected = new[] { Post(10, 1), Post(10, 2), Post(20, 3) };
        var converted = new IMessage[]
        {
            Message(10, 1),
            Message(20, 3)
        };

        var items = GetForYouHandler.BuildMessageItems(selected, converted);

        var item = Assert.Single(items);
        Assert.Equal(3, Assert.IsType<TFeedItemMessage>(item).Message.Id);
    }

    private static IMessageReadModel Post(long peerId, int messageId)
    {
        var post = new MessageReadModel();
        Set(post, nameof(MessageReadModel.OwnerPeerId), peerId);
        Set(post, nameof(MessageReadModel.MessageId), messageId);
        Set(post, nameof(MessageReadModel.GroupedId), peerId == 10 ? 100L : null);
        return post;
    }

    private static TMessage Message(long peerId, int messageId) => new()
    {
        Id = messageId,
        PeerId = new TPeerChannel { ChannelId = peerId }
    };

    private static void Set<T>(T target, string name, object? value)
    {
        for (var type = typeof(T); type != null; type = type.BaseType)
        {
            var property = type.GetProperty(name, System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.DeclaredOnly);
            if (property?.SetMethod != null)
            {
                property.SetValue(target, value);
                return;
            }
        }

        throw new InvalidOperationException($"Writable property '{name}' not found.");
    }
}
