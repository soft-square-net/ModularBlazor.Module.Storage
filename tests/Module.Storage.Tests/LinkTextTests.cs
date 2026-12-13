using soft.square.net.Module.Storage.Dialogs;
using Xunit;

namespace soft.square.net.Module.Storage.Tests;

public class LinkTextTests
{
    // Shaped like a presigned S3 link: the file name travels, quoted, in the query.
    private const string Presigned =
        "https://bucket.s3.us-east-1.amazonaws.com/t/a/file?response-content-disposition=inline%3B%20filename%3D%22a%20b.jpg%22&X-Amz-Signature=abc";

    [Fact]
    public void An_absolute_link_stays_encoded()
    {
        var text = StorageUi.Absolute(new Uri(Presigned), gateway: null);
        Assert.Equal(Presigned, text);
        Assert.DoesNotContain('"', text);
    }

    [Fact]
    public void A_relative_link_goes_through_the_gateway_and_stays_encoded()
    {
        var text = StorageUi.Absolute(new Uri("/api/storage/blobs?name=a%20%22b%22", UriKind.Relative), new Uri("https://gateway.test/"));
        Assert.Equal("https://gateway.test/api/storage/blobs?name=a%20%22b%22", text);
    }
}
