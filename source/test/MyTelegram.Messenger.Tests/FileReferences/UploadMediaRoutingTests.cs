using MyTelegram.Messenger.QueryServer.BackgroundServices;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.FileReferences;

public class UploadMediaRoutingTests
{
    [Fact]
    public void Album_photo_uploads_use_the_authenticated_messenger_response_path()
    {
        var photo = new TInputMediaUploadedPhoto { File = new TInputFile() };

        FileDownloadLaneRouter.ShouldDispatchUploadToMessenger(123, photo).ShouldBeTrue();
        FileDownloadLaneRouter.ShouldDispatchUploadToMessenger(0, photo).ShouldBeFalse();
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/jpeg")]
    [InlineData("video/mp4")]
    public void Album_document_uploads_use_the_authenticated_messenger_response_path(string mimeType)
    {
        var document = new TInputMediaUploadedDocument
        {
            File = new TInputFile(),
            MimeType = mimeType,
            Attributes = []
        };

        FileDownloadLaneRouter.ShouldDispatchUploadToMessenger(123, document).ShouldBeTrue();
        FileDownloadLaneRouter.ShouldDispatchUploadToMessenger(0, document).ShouldBeFalse();
    }

    [Fact]
    public void Existing_document_references_are_not_fresh_uploads()
    {
        var reference = new TInputMediaDocument { Id = new TInputDocument() };
        FileDownloadLaneRouter.ShouldDispatchUploadToMessenger(123, reference).ShouldBeFalse();
    }
}
