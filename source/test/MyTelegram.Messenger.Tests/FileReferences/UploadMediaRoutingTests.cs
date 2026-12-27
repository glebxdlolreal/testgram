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

    [Fact]
    public void Ordinary_documents_still_go_to_the_file_server()
    {
        var document = new TInputMediaUploadedDocument
        {
            File = new TInputFile(), MimeType = "application/pdf", Attributes = []
        };

        FileDownloadLaneRouter.ShouldDispatchUploadToMessenger(123, document).ShouldBeFalse();
    }
}
