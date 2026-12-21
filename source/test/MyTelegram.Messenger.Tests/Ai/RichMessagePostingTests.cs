using EventFlow.Queries;
using Microsoft.Extensions.Configuration;
using Moq;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Documents;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Ai;

public sealed class RichMessagePostingTests
{
    [Fact]
    public void Markdown_preserves_nested_blocks_checkboxes_math_and_table_headers()
    {
        var blocks = RichMarkup.Parse("""
            > ## Heading
            >
            > - [x] done
            > - [ ] open

            | Formula | Result |
            | --- | --- |
            | $x^2$ | 4 |

            $$
            x = 2
            $$
            """, true, []);
        var quote = blocks[0].ShouldBeOfType<TPageBlockBlockquoteBlocks>();
        quote.Blocks[0].ShouldBeOfType<TPageBlockHeading2>();
        var list = quote.Blocks[1].ShouldBeOfType<TPageBlockList>();
        list.Items[0].ShouldBeOfType<TPageListItemText>().Checked.ShouldBeTrue();
        var open = list.Items[1].ShouldBeOfType<TPageListItemText>();
        open.Checkbox.ShouldBeTrue();
        open.Checked.ShouldBeFalse();
        var table = blocks[1].ShouldBeOfType<TPageBlockTable>();
        table.Rows[0].Cells[0].Header.ShouldBeTrue();
        table.Rows[1].Cells[0].Text.ShouldBeOfType<TTextMath>().Source.ShouldBe("x^2");
        blocks[2].ShouldBeOfType<TPageBlockMath>().Source.ShouldBe("x = 2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Auto_links_obey_noautolink_and_preserve_explicit_links_and_code(bool noLinks)
    {
        using var config = new AppConfigHelper();
        var documents = new Mock<IDocumentReader>();
        documents.Setup(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
        var service = new RichMessageService(documents.Object, null!, null!, null!, config, null!, null!);
        var result = await service.ResolveAsync(Mock.Of<IRequestInput>(), new TInputRichMessageHTML
        {
            Html = "<p>😀 @testgram #topic</p><p><a href='https://example.com'>test.com</a><code>@testgram</code></p>",
            Noautolink = noLinks
        });
        var text = result.Blocks[0].ShouldBeOfType<TPageBlockParagraph>().Text;
        RichMarkup.Plain(text).ShouldBe("😀 @testgram #topic");
        if (noLinks) text.ShouldBeOfType<TTextPlain>();
        else
        {
            var parts = text.ShouldBeOfType<TTextConcat>().Texts;
            parts[1].ShouldBeOfType<TTextMention>();
            parts[3].ShouldBeOfType<TTextHashtag>();
        }
        var manual = result.Blocks[1].ShouldBeOfType<TPageBlockParagraph>().Text.ShouldBeOfType<TTextConcat>();
        manual.Texts[0].ShouldBeOfType<TTextUrl>().Text.ShouldBeOfType<TTextPlain>();
        manual.Texts[1].ShouldBeOfType<TTextFixed>().Text.ShouldBeOfType<TTextPlain>();
    }

    [Fact]
    public async Task Nested_input_map_becomes_a_client_page_block()
    {
        using var config = new AppConfigHelper();
        var documents = new Mock<IDocumentReader>();
        documents.Setup(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
        var service = new RichMessageService(documents.Object, null!, null!, null!, config, null!, null!);
        var map = new TInputPageBlockMap
        {
            Geo = new TInputGeoPoint { Lat = 12.5, Long = -30 }, Zoom = 10, W = 320, H = 180,
            Caption = new TPageCaption { Text = new TTextEmpty(), Credit = new TTextEmpty() }
        };
        var input = new TInputRichMessage
        {
            Blocks = [new TPageBlockBlockquoteBlocks { Blocks = [map], Caption = new TTextEmpty() }]
        };
        var result = await service.ResolveAsync(Mock.Of<IRequestInput>(), input);
        var quote = result.Blocks.Single().ShouldBeOfType<TPageBlockBlockquoteBlocks>();
        var output = quote.Blocks.Single().ShouldBeOfType<TPageBlockMap>();
        output.Geo.ShouldBeOfType<TGeoPoint>().Lat.ShouldBe(12.5);
        output.Zoom.ShouldBe(10);
    }

    [Theory]
    [InlineData("3", true)]
    [InlineData("2", false)]
    [InlineData("0", false)]
    [InlineData("invalid", false)]
    [InlineData("", true)]
    public async Task TableWidthIncludesSpanningCellsBeforeReadingDocuments(string limit, bool allowed)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["App:AppConfig:rich_message_max_table_cols"] = limit;
        using var config = new AppConfigHelper(configuration: settings);
        var documents = new Mock<IDocumentReader>();
        documents.Setup(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
        var service = new RichMessageService(documents.Object, Mock.Of<IQueryProcessor>(), null!, null!, config,
            null!, Mock.Of<IMessageEncryptionHelper>());
        var row = new TPageTableRow { Cells = [new TPageTableCell { Colspan = 2 }, new TPageTableCell()] };
        var content = new TInputRichMessage { Blocks = [new TPageBlockTable { Title = new TTextEmpty(), Rows = [row] }] };
        var input = Mock.Of<IRequestInput>();
        if (allowed)
            Assert.Single((await service.ResolveAsync(input, content)).Blocks);
        else
        {
            await Assert.ThrowsAsync<RpcException>(() => service.ResolveAsync(input, content));
            documents.Verify(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
    }

    [Theory]
    [InlineData("enabled", false, null)]
    [InlineData("premium", true, null)]
    [InlineData("premium", false, "PREMIUM_ACCOUNT_REQUIRED")]
    [InlineData("disabled", true, "CHAT_WRITE_FORBIDDEN")]
    [InlineData("unexpected", true, "CHAT_WRITE_FORBIDDEN")]
    [InlineData(AppConfigHelper.RemoveSentinel, true, "CHAT_WRITE_FORBIDDEN")]
    public async Task PublicationUsesEffectiveConfigAndCallerPremium(string mode, bool premium, string? error)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:AppConfig:rich_message_posting"] = mode
        }).Build();
        using var config = new AppConfigHelper(configuration: settings);
        var input = Mock.Of<IRequestInput>(x => x.UserId == 1234);
        var queries = new Mock<IQueryProcessor>(MockBehavior.Strict);
        queries.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == 1234), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUserReadModel>(x => x.Premium == premium));
        var documents = new Mock<IDocumentReader>();
        documents.Setup(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
        var service = new RichMessageService(documents.Object, queries.Object, null!, null!, config, null!,
            Mock.Of<IMessageEncryptionHelper>());
        var content = new TInputRichMessageMarkdown { Markdown = "Hello" };
        var preview = new TRichMessage
        {
            Blocks = [new TPageBlockParagraph { Text = new TTextPlain { Text = "Hello" } }],
            Photos = [], Documents = []
        };
        if (error == null)
        {
            (await service.StoreAsync(input, content)).Data.ShouldNotBeEmpty();
            (await service.StoreAsync(input, preview)).Data.ShouldNotBeEmpty();
        }
        else
        {
            var denied = await Should.ThrowAsync<RpcException>(() => service.StoreAsync(input, content));
            denied.RpcError.Message.ShouldBe(error);
            var deniedPreview = await Should.ThrowAsync<RpcException>(() => service.StoreAsync(input, preview));
            deniedPreview.RpcError.Message.ShouldBe(error);
            documents.Verify(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()), Times.Never());
            (await service.ResolveAsync(input, content)).Blocks.ShouldNotBeEmpty();
        }
        queries.Verify(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()),
            mode == "premium" ? Times.Exactly(2) : Times.Never());
    }
}
