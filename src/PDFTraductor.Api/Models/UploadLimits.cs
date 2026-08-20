namespace PDFTraductor.Api.Models;

public sealed class UploadLimits
{
    public long MaxBytes { get; set; }
    public string[] AllowedContentTypes { get; set; } = new[] { "application/pdf", "application/octet-stream" };
    public byte[] PdfMagicNumber { get; set; } = "%PDF-"u8.ToArray();
}
