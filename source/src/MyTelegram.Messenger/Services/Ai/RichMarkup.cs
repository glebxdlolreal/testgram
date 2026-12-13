using System.Net;
using HtmlAgilityPack;
using Markdig;

namespace MyTelegram.Messenger.Services.Ai;

internal static class RichMarkup
{
    internal static RpcException Invalid() => new(new RpcError(400, "RICH_MESSAGE_INVALID"));
    private static string E(string text) => WebUtility.HtmlEncode(text);
    private static string Tag(string tag, string body) => $"<{tag}>{body}</{tag}>";
    public static string Plain(IRichText text) => VisibleText(InlineHtml(text));

    public static string VisibleText(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return HtmlEntity.DeEntitize(doc.DocumentNode.InnerText);
    }

    public static string BlockHtml(IPageBlock block) => block switch
    {
        TPageBlockParagraph b => Tag("p", InlineHtml(b.Text)),
        TPageBlockTitle b => Tag("h1", InlineHtml(b.Text)),
        TPageBlockHeader b => Tag("h2", InlineHtml(b.Text)),
        TPageBlockSubheader b => Tag("h3", InlineHtml(b.Text)),
        TPageBlockHeading1 b => Tag("h1", InlineHtml(b.Text)),
        TPageBlockHeading2 b => Tag("h2", InlineHtml(b.Text)),
        TPageBlockHeading3 b => Tag("h3", InlineHtml(b.Text)),
        TPageBlockHeading4 b => Tag("h4", InlineHtml(b.Text)),
        TPageBlockHeading5 b => Tag("h5", InlineHtml(b.Text)),
        TPageBlockHeading6 b => Tag("h6", InlineHtml(b.Text)),
        TPageBlockPreformatted b => Tag("pre", InlineHtml(b.Text)),
        TPageBlockDivider => "<hr>",
        TPageBlockBlockquote b => Tag("blockquote", InlineHtml(b.Text)),
        TPageBlockBlockquoteBlocks b => Tag("blockquote", string.Concat(b.Blocks.Select(BlockHtml))),
        TPageBlockList b => Tag("ul", string.Concat(b.Items.Select(i => Tag("li", i switch
        {
            TPageListItemText t => InlineHtml(t.Text),
            TPageListItemBlocks t => string.Concat(t.Blocks.Select(BlockHtml)), _ => throw Invalid()
        })))),
        TPageBlockOrderedList b => Tag("ol", string.Concat(b.Items.Select(i => Tag("li", i switch
        {
            TPageListOrderedItemText t => InlineHtml(t.Text),
            TPageListOrderedItemBlocks t => string.Concat(t.Blocks.Select(BlockHtml)), _ => throw Invalid()
        })))),
        TPageBlockTable b => Tag("table", string.Concat(b.Rows.OfType<TPageTableRow>().Select(r =>
            Tag("tr", string.Concat(r.Cells.OfType<TPageTableCell>().Select(c =>
                Tag(c.Header ? "th" : "td", c.Text == null ? "" : InlineHtml(c.Text)))))))),
        TPageBlockMath b => Tag("math", E(b.Source)),
        TPageBlockDetails b => Tag("details", Tag("summary", InlineHtml(b.Title)) + string.Concat(b.Blocks.Select(BlockHtml))),
        TPageBlockPhoto b => $"<img src=\"attach://{b.PhotoId}\">",
        TPageBlockDocument b => $"<document src=\"attach://{b.DocumentId}\"></document>",
        TPageBlockVideo b => $"<video src=\"attach://{b.VideoId}\"></video>",
        TPageBlockAudio b => $"<audio src=\"attach://{b.AudioId}\"></audio>",
        _ => throw Invalid()
    };

    internal static string InlineHtml(IRichText text) => text switch
    {
        TTextPlain t => E(t.Text), TTextEmpty => "",
        TTextConcat t => string.Concat(t.Texts.Select(InlineHtml)),
        TTextBold t => Tag("b", InlineHtml(t.Text)), TTextItalic t => Tag("i", InlineHtml(t.Text)),
        TTextUnderline t => Tag("u", InlineHtml(t.Text)), TTextStrike t => Tag("s", InlineHtml(t.Text)),
        TTextFixed t => Tag("code", InlineHtml(t.Text)), TTextSpoiler t => Tag("tg-spoiler", InlineHtml(t.Text)),
        TTextUrl t => $"<a href=\"{E(t.Url)}\">{InlineHtml(t.Text)}</a>",
        TTextCustomEmoji t => $"<tg-emoji emoji-id=\"{t.DocumentId}\">{E(t.Alt)}</tg-emoji>",
        TTextSubscript t => Tag("sub", InlineHtml(t.Text)), TTextSuperscript t => Tag("sup", InlineHtml(t.Text)),
        TTextMarked t => Tag("mark", InlineHtml(t.Text)), TTextDiff t => InlineHtml(t.Text),
        TTextEmail t => $"<a href=\"mailto:{E(t.Email)}\">{InlineHtml(t.Text)}</a>",
        TTextPhone t => $"<a href=\"tel:{E(t.Phone)}\">{InlineHtml(t.Text)}</a>",
        TTextMentionName t => $"<a href=\"tg://user?id={t.UserId}\">{InlineHtml(t.Text)}</a>",
        TTextMath t => Tag("math", E(t.Source)), TTextImage t => $"<img src=\"attach://{t.DocumentId}\">",
        TTextAutoUrl t => InlineHtml(t.Text), TTextAutoEmail t => InlineHtml(t.Text),
        TTextAutoPhone t => InlineHtml(t.Text), TTextHashtag t => InlineHtml(t.Text),
        TTextMention t => InlineHtml(t.Text), TTextCashtag t => InlineHtml(t.Text),
        TTextBotCommand t => InlineHtml(t.Text), TTextBankCard t => InlineHtml(t.Text),
        TTextTonAddress t => InlineHtml(t.Text), TTextDate t => InlineHtml(t.Text),
        _ => throw Invalid()
    };

    internal static TVector<IPageBlock> Parse(string content, bool markdown, Dictionary<string, long> files)
    {
        var doc = new HtmlDocument { OptionMaxNestedChildNodes = 64 };
        doc.LoadHtml(markdown ? Markdown.ToHtml(content) : content);
        TVector<IPageBlock> blocks = [];
        List<IRichText> run = [];
        foreach (var n in doc.DocumentNode.ChildNodes)
        {
            if (n.NodeType == HtmlNodeType.Comment) continue;
            var block = Block(n);
            if (block == null)
            {
                if (run.Count != 0 || !string.IsNullOrWhiteSpace(n.OuterHtml)) run.Add(Inline(n));
            }
            else { Flush(); blocks.Add(block); }
        }
        Flush();
        return blocks;

        void Flush()
        {
            if (run.Count == 0) return;
            blocks.Add(new TPageBlockParagraph { Text = Concat(run) });
            run.Clear();
        }
        IRichText Children(HtmlNode n) => Concat(n.ChildNodes.Where(c => c.NodeType != HtmlNodeType.Comment).Select(Inline));
        static IRichText Concat(IEnumerable<IRichText> seq)
        {
            TVector<IRichText> list = [.. seq];
            return list.Count switch { 0 => new TTextEmpty(), 1 => list[0], _ => new TTextConcat { Texts = list } };
        }
        long FileId(HtmlNode n)
        {
            var name = n.GetAttributeValue("src", "");
            if (name.StartsWith("attach://", StringComparison.Ordinal)) name = name[9..];
            return files.TryGetValue(name, out var id) ? id : throw Invalid();
        }
        static TPageCaption Caption() => new() { Text = new TTextEmpty(), Credit = new TTextEmpty() };
        IPageBlock? Block(HtmlNode n) => n.Name switch
        {
            "p" when n.ChildNodes.Count == 1 && n.FirstChild.Name == "img" => Block(n.FirstChild),
            "p" or "div" => new TPageBlockParagraph { Text = Children(n) },
            "h1" => new TPageBlockHeading1 { Text = Children(n) }, "h2" => new TPageBlockHeading2 { Text = Children(n) },
            "h3" => new TPageBlockHeading3 { Text = Children(n) }, "h4" => new TPageBlockHeading4 { Text = Children(n) },
            "h5" => new TPageBlockHeading5 { Text = Children(n) }, "h6" => new TPageBlockHeading6 { Text = Children(n) },
            "pre" => new TPageBlockPreformatted { Text = new TTextPlain { Text = HtmlEntity.DeEntitize(n.InnerText) }, Language = "" },
            "hr" => new TPageBlockDivider(), "blockquote" => new TPageBlockBlockquote { Text = Children(n), Caption = new TTextEmpty() },
            "ul" => new TPageBlockList { Items = [.. n.Elements("li").Select(i => new TPageListItemText { Text = Children(i) })] },
            "ol" => new TPageBlockOrderedList { Items = [.. n.Elements("li").Select(i => new TPageListOrderedItemText { Text = Children(i) })] },
            "img" or "photo" => new TPageBlockPhoto { PhotoId = FileId(n), Caption = Caption() },
            "video" => new TPageBlockVideo { VideoId = FileId(n), Caption = Caption() },
            "audio" => new TPageBlockAudio { AudioId = FileId(n), Caption = Caption() },
            "document" => new TPageBlockDocument { DocumentId = FileId(n), Caption = Caption() },
            _ => null
        };
        IRichText Inline(HtmlNode n) => n.Name switch
        {
            "#text" => new TTextPlain { Text = HtmlEntity.DeEntitize(n.InnerText) },
            "br" => new TTextPlain { Text = "\n" }, "b" or "strong" => new TTextBold { Text = Children(n) },
            "i" or "em" => new TTextItalic { Text = Children(n) }, "u" or "ins" => new TTextUnderline { Text = Children(n) },
            "s" or "strike" or "del" => new TTextStrike { Text = Children(n) }, "code" => new TTextFixed { Text = Children(n) },
            "sub" => new TTextSubscript { Text = Children(n) }, "sup" => new TTextSuperscript { Text = Children(n) },
            "tg-spoiler" => new TTextSpoiler { Text = Children(n) },
            "a" => new TTextUrl { Text = Children(n), Url = HtmlEntity.DeEntitize(n.GetAttributeValue("href", "")) },
            "tg-emoji" => new TTextCustomEmoji { DocumentId = n.GetAttributeValue("emoji-id", 0L), Alt = HtmlEntity.DeEntitize(n.InnerText) },
            "img" => new TTextImage { DocumentId = FileId(n), W = n.GetAttributeValue("width", 0), H = n.GetAttributeValue("height", 0) },
            "script" or "style" or "iframe" => throw Invalid(),
            _ => Children(n)
        };
    }
}
