using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class PdfValidatorTests
{
    [Fact]
    public async Task AcceptsValidPdf()
    {
        var validator = new PdfValidator(maxBytes: 1024);
        var data = CreatePdfBytes(64);

        using var stream = new MemoryStream(data);
        await validator.ValidateAsync(stream, "doc.pdf", "application/pdf", CancellationToken.None);
    }

    [Fact]
    public async Task RejectsBadExtension()
    {
        var validator = new PdfValidator(maxBytes: 1024);
        var data = CreatePdfBytes(64);

        using var stream = new MemoryStream(data);
        var ex = await Assert.ThrowsAsync<PdfValidationException>(async () =>
            await validator.ValidateAsync(stream, "doc.txt", "application/pdf", CancellationToken.None));
        Assert.Equal("bad_extension", ex.Code);
    }

    [Fact]
    public async Task RejectsBadMagicNumber()
    {
        var validator = new PdfValidator(maxBytes: 1024);
        var data = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A }; // ZIP header

        using var stream = new MemoryStream(data);
        var ex = await Assert.ThrowsAsync<PdfValidationException>(async () =>
            await validator.ValidateAsync(stream, "doc.pdf", "application/pdf", CancellationToken.None));
        Assert.Equal("bad_magic_number", ex.Code);
    }

    [Fact]
    public async Task RejectsOversizedFile()
    {
        var validator = new PdfValidator(maxBytes: 128);
        var data = CreatePdfBytes(256);

        using var stream = new MemoryStream(data);
        var ex = await Assert.ThrowsAsync<PdfValidationException>(async () =>
            await validator.ValidateAsync(stream, "doc.pdf", "application/pdf", CancellationToken.None));
        Assert.Equal("too_big", ex.Code);
    }

    [Fact]
    public async Task AcceptsPdfContentTypeAsOctetStream()
    {
        var validator = new PdfValidator(maxBytes: 1024);
        var data = CreatePdfBytes(64);

        using var stream = new MemoryStream(data);
        await validator.ValidateAsync(stream, "doc.pdf", "application/octet-stream", CancellationToken.None);
    }

    private static byte[] CreatePdfBytes(int sizeHint)
    {
        var head = "%PDF-1.7\n"u8.ToArray();
        var tail = new byte[Math.Max(0, sizeHint - head.Length)];
        Array.Fill(tail, (byte)0x20);
        var combined = new byte[head.Length + tail.Length];
        Buffer.BlockCopy(head, 0, combined, 0, head.Length);
        Buffer.BlockCopy(tail, 0, combined, head.Length, tail.Length);
        return combined;
    }
}
