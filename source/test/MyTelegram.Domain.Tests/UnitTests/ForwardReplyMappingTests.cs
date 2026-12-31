using MyTelegram.Domain.Sagas;
using MyTelegram.Schema;

namespace MyTelegram.Domain.Tests.UnitTests;

public sealed class ForwardReplyMappingTests
{
    [Fact]
    public void In_batch_reply_remaps_ids_and_preserves_quote_poll_and_todo_fields()
    {
        var quoteRich = new TVector<IRichText>(new TTextPlain { Text = "quoted" });
        var pollOption = new ReadOnlyMemory<byte>([1, 2, 3]);
        var original = new TInputReplyToMessage
        {
            ReplyToMsgId = 12,
            TopMsgId = 9,
            QuoteText = "quoted",
            QuoteOffset = 4,
            QuoteRich = quoteRich,
            MonoforumPeerId = new TInputPeerSelf(),
            TodoItemId = 6,
            PollOption = pollOption
        };

        var mapped = ForwardMessageSaga.MapReplyToMessage(original, 120, 90);

        mapped.ReplyToMsgId.ShouldBe(120);
        mapped.TopMsgId.ShouldBe(90);
        mapped.QuoteText.ShouldBe(original.QuoteText);
        mapped.QuoteOffset.ShouldBe(original.QuoteOffset);
        mapped.QuoteRich.ShouldBeSameAs(quoteRich);
        mapped.MonoforumPeerId.ShouldBeSameAs(original.MonoforumPeerId);
        mapped.TodoItemId.ShouldBe(original.TodoItemId);
        mapped.PollOption!.Value.ToArray().ShouldBe(pollOption.ToArray());
    }
}
