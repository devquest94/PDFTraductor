namespace PDFTraductor.Api.Services;

public sealed class PdfValidationException : Exception
{
    public string Code { get; }

    public PdfValidationException(string code, string message) : base(message)
    {
        Code = code;
    }
}

public interface IPdfValidator
{
    Task ValidateAsync(Stream stream, string? fileName, string? contentType, CancellationToken cancellationToken);
    long MaxBytes { get; }
}

public sealed class PdfValidator : IPdfValidator
{
    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();

    private readonly long _maxBytes;

    public PdfValidator(long maxBytes)
    {
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Max bytes must be positive.");
        }

        _maxBytes = maxBytes;
    }

    public long MaxBytes => _maxBytes;

    public Task ValidateAsync(Stream stream, string? fileName, string? contentType, CancellationToken cancellationToken)
    {
        if (stream is null)
        {
            throw new PdfValidationException("no_stream", "No file stream was provided.");
        }

        if (!string.IsNullOrWhiteSpace(contentType)
            && !string.Equals(contentType, "application/pdf", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new PdfValidationException(
                "bad_content_type",
                $"Unsupported content-type '{contentType}'. Expected application/pdf.");
        }

        var name = fileName ?? string.Empty;
        var ext = Path.GetExtension(name);
        if (!string.IsNullOrWhiteSpace(ext) && !string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            throw new PdfValidationException(
                "bad_extension",
                $"Only .pdf files are accepted. Got '{ext}'.");
        }

        if (stream.CanSeek)
        {
            if (stream.Length > _maxBytes)
            {
                throw new PdfValidationException(
                    "too_big",
                    $"File exceeds the maximum allowed size of {_maxBytes / (1024 * 1024)} MB.");
            }
        }

        var buffer = new byte[PdfMagic.Length];
        var read = ReadUpTo(stream, buffer, cancellationToken);
        if (read < PdfMagic.Length)
        {
            throw new PdfValidationException(
                "empty_or_truncated",
                "File is empty or too small to be a valid PDF.");
        }

        for (int i = 0; i < PdfMagic.Length; i++)
        {
            if (buffer[i] != PdfMagic[i])
            {
                throw new PdfValidationException(
                    "bad_magic_number",
                    "File does not start with the %PDF- header.");
            }
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        return Task.CompletedTask;
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }
}
