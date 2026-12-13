using System.Collections;


namespace MyTelegram.Messenger.Services.Ai;

// Remote Telegram file references have no meaning on Testgram. Only send an opaque link for local
// media, then replace that link with the original, already authorized object in the returned tree.
internal sealed class RichEditMarkup(TRichMessage source)
{
    private readonly Dictionary<string, IObject> links = [];
    private readonly string prefix = $"https://attachments.invalid/{Guid.NewGuid():N}/";

    public string Encode()
    {
        var clone = source.ToBytes().ToTObject<TRichMessage>()!;
        Transform(clone, node => node switch
        {
            TPageBlockPhoto or TPageBlockVideo or TPageBlockAudio or TPageBlockDocument =>
                new TPageBlockParagraph { Text = Link(node, "Attachment") },
            TTextCustomEmoji e => Link(e, e.Alt),
            TTextImage => Link(node, "Image"),
            TTextMentionName m => Link(node, RichMarkup.Plain(m.Text)),
            _ => node
        });
        return string.Join("\n", clone.Blocks.Select(RichMarkup.BlockHtml));
    }

    private TTextUrl Link(IObject value, string text)
    {
        var url = prefix + links.Count;
        links.Add(url, value);
        return new TTextUrl { Url = url, Text = new TTextPlain { Text = text } };
    }

    public TRichMessage Restore(TRichMessage result)
    {
        var seen = new HashSet<string>();
        Transform(result, node =>
        {
            var link = node switch { TPageBlockParagraph { Text: TTextUrl u } => u, TTextUrl u => u, _ => null };
            if (link != null && links.TryGetValue(link.Url.TrimEnd('/'), out var original)
                && (node is IPageBlock) == (original is IPageBlock))
            {
                seen.Add(link.Url.TrimEnd('/'));
                return original;
            }
            if (node is TPageBlockPhoto or TPageBlockVideo or TPageBlockAudio or TPageBlockDocument or TTextCustomEmoji or TTextImage or TTextMentionName)
                throw new RpcException(AiTextService.AiRequestFailedError);
            return node;
        });
        if (seen.Count != links.Count) throw new RpcException(AiTextService.AiRequestFailedError);
        result.Documents = source.Documents;
        result.Photos = source.Photos;
        return result;
    }

    private static void Transform(IObject node, Func<IObject, IObject> visit)
    {
        foreach (var p in node.GetType().GetProperties().Where(p => p.CanWrite && p.Name is not "Documents" and not "Photos"))
        {
            var value = p.GetValue(node);
            if (value is IEnumerable list && value is not string)
            {
                // TVector<T> implements the generic IList<T>, not the non-generic IList.
                var indexer = value.GetType().GetProperty("Item");
                var index = 0;
                foreach (var child in list.Cast<object>().ToArray())
                {
                    if (child is IObject part)
                    {
                        var updated = Walk(part);
                        if (!ReferenceEquals(updated, part)) indexer!.SetValue(value, updated, [index]);
                    }
                    index++;
                }
            }
            else if (value is IObject child) p.SetValue(node, Walk(child));
        }
        IObject Walk(IObject child)
        {
            var result = visit(child);
            if (ReferenceEquals(result, child)) Transform(child, visit);
            return result;
        }
    }
}
