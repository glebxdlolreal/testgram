using System.Net;
using System.Text;

namespace MyTelegram.Messenger.Services.Ai;

/// <summary>Maps UTF-16 entities to Telegram rich HTML and back to the editor's two text views.</summary>
internal sealed class AiFormattedText
{
    private readonly Dictionary<string, IMessageEntity> originals = new(StringComparer.Ordinal);
    private readonly string prefix = $"https://entities.invalid/{Guid.NewGuid():N}/";

    public string Encode(ITextWithEntities input)
    {
        MessageEntityValidator.Validate(input.Text, input.Entities);
        var text = input.Text;
        var entities = input.Entities.Where(e => MessageEntityKinds.GetKind(e) != MessageEntityKind.Dropped)
            .OrderBy(e => e.Offset).ThenByDescending(e => e.Length).ToArray();
        var ends = new Stack<(int End, string Tag)>();
        var html = new StringBuilder();
        var position = 0;
        foreach (var entity in entities)
        {
            while (ends.TryPeek(out var top) && top.End <= entity.Offset)
            {
                AppendTo(top.End);
                html.Append("</").Append(ends.Pop().Tag).Append('>');
            }
            if (ends.TryPeek(out var parent) && entity.Offset + entity.Length > parent.End)
                RpcErrors.RpcErrors400.EntityBoundsInvalid.ThrowRpcError();
            AppendTo(entity.Offset);
            var tag = entity switch
            {
                TMessageEntityBold => "b", TMessageEntityItalic => "i", TMessageEntityUnderline => "u",
                TMessageEntityStrike => "s", TMessageEntityCode => "code", TMessageEntityPre => "pre",
                TMessageEntityBlockquote => "blockquote", TMessageEntitySpoiler => "tg-spoiler", _ => "a"
            };
            html.Append('<').Append(tag);
            if (tag == "a")
            {
                // A foreign Telegram DC cannot resolve a Testgram document or user. An opaque link
                // lets the editor reposition the visible text without sending that local identifier.
                var url = prefix + originals.Count;
                originals.Add(url, entity);
                html.Append(" href=\"").Append(url).Append('"');
            }
            html.Append('>');
            ends.Push((entity.Offset + entity.Length, tag));
        }
        while (ends.TryPop(out var top))
        {
            AppendTo(top.End);
            html.Append("</").Append(top.Tag).Append('>');
        }
        AppendTo(text.Length);
        return html.ToString();

        void AppendTo(int end)
        {
            html.Append(WebUtility.HtmlEncode(text[position..end]));
            position = end;
        }
    }

    public Schema.Messages.TComposedMessageWithAI Decode(TRichMessage rich, bool showDiff)
    {
        var result = new StringBuilder();
        var diff = new StringBuilder();
        TVector<IMessageEntity> entities = [], changes = [];
        foreach (var block in rich.Blocks)
        {
            if (result.Length > 0) { result.Append('\n'); diff.Append('\n'); }
            switch (block)
            {
                case TPageBlockParagraph p: Append(p.Text); break;
                case TPageBlockPreformatted p: Append(p.Text, new TMessageEntityPre { Language = p.Language }); break;
                case TPageBlockBlockquote p: Append(p.Text, new TMessageEntityBlockquote { Collapsed = p.Collapsed }); break;
                default:
                    var html = RichMarkup.BlockHtml(block);
                    Append(new TTextPlain { Text = RichMarkup.VisibleText(html) });
                    break;
            }
        }
        return new()
        {
            ResultText = new TTextWithEntities { Text = result.ToString(), Entities = [.. entities.OrderBy(e => e.Offset).ThenByDescending(e => e.Length)] },
            DiffText = showDiff ? new TTextWithEntities { Text = diff.ToString(), Entities = changes } : null
        };

        void Append(IRichText node, IMessageEntity? outer = null)
        {
            var start = result.Length;
            switch (node)
            {
                case TTextEmpty: break;
                case TTextPlain p: result.Append(p.Text); diff.Append(p.Text); break;
                case TTextConcat c: foreach (var part in c.Texts) Append(part); break;
                case TTextDiff d:
                    var old = RichMarkup.Plain(d.OldText);
                    var before = diff.Length;
                    Append(d.Text);
                    var length = diff.Length - before;
                    if (length == 0) diff.Append(old);
                    if (length != 0 || old.Length != 0)
                    {
                        IMessageEntity change = old.Length == 0 ? new TMessageEntityDiffInsert()
                            : length == 0 ? new TMessageEntityDiffDelete() : new TMessageEntityDiffReplace { OldText = old };
                        change.Offset = before;
                        change.Length = diff.Length - before;
                        changes.Add(change);
                    }
                    break;
                case TTextUrl u:
                    var entity = originals.TryGetValue(u.Url.TrimEnd('/'), out var original)
                        ? original.ToBytes().ToTObject<IMessageEntity>()!
                        : new TMessageEntityTextUrl { Url = u.Url };
                    Append(u.Text, entity);
                    break;
                case TTextBold b: Append(b.Text, new TMessageEntityBold()); break;
                case TTextItalic i: Append(i.Text, new TMessageEntityItalic()); break;
                case TTextUnderline u: Append(u.Text, new TMessageEntityUnderline()); break;
                case TTextStrike s: Append(s.Text, new TMessageEntityStrike()); break;
                case TTextFixed f: Append(f.Text, new TMessageEntityCode()); break;
                case TTextSpoiler s: Append(s.Text, new TMessageEntitySpoiler()); break;
                default:
                    var visible = RichMarkup.Plain(node);
                    result.Append(visible);
                    diff.Append(visible);
                    break;
            }
            if (outer != null && result.Length > start)
            {
                outer.Offset = start;
                outer.Length = result.Length - start;
                entities.Add(outer);
            }
        }
    }
}
