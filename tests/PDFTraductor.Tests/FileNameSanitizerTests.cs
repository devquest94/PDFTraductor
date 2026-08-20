using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class FileNameSanitizerTests
{
    [Theory]
    [InlineData("document.pdf", "document.pdf")]
    [InlineData("My Doc.PDF", "My Doc.pdf")]
    [InlineData("../etc/passwd.pdf", "passwd.pdf")]
    [InlineData("..\\..\\Windows\\System32\\evil.pdf", "evil.pdf")]
    public void StripsUnsafeCharactersAndNormalizesName(string input, string expected)
    {
        var sut = new FileNameSanitizer();
        var result = sut.Sanitize(input);
        Assert.Equal(expected, result.DownloadFileName);
        Assert.EndsWith(".pdf", result.StoredFileName);
        Assert.DoesNotContain('/', result.StoredFileName);
        Assert.DoesNotContain('\\', result.StoredFileName);
    }

    [Fact]
    public void UsesGuidAsStoredFileName()
    {
        var sut = new FileNameSanitizer();
        var r = sut.Sanitize("valid.pdf");
        Assert.Matches("^[0-9a-f]{32}\\.pdf$", r.StoredFileName);
    }

    [Fact]
    public void FallsBackForEmptyInput()
    {
        var sut = new FileNameSanitizer();
        Assert.Equal("document.pdf", sut.Sanitize(null).DownloadFileName);
        Assert.Equal("document.pdf", sut.Sanitize("").DownloadFileName);
        Assert.Equal("document.pdf", sut.Sanitize("   ").DownloadFileName);
    }
}
