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
        if (error == null)
        {
            (await service.StoreAsync(input, content)).Data.ShouldNotBeEmpty();
        }
        else
        {
            var denied = await Should.ThrowAsync<RpcException>(() => service.StoreAsync(input, content));
            denied.RpcError.Message.ShouldBe(error);
            documents.Verify(d => d.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()), Times.Never());
            (await service.ResolveAsync(input, content)).Blocks.ShouldNotBeEmpty();
        }
        queries.Verify(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()),
            mode == "premium" ? Times.Once() : Times.Never());
    }
}
