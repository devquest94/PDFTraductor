namespace PDFTraductor.Api.Services.Preflight;

public enum PdfPreflightSeverity
{
    Info,
    Warning,
    Error
}

public sealed class PdfDocumentMetadata
{
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Subject { get; set; }
    public string? Keywords { get; set; }
}

public sealed class GeometryMismatch
{
    public int PageIndex { get; set; }
    public double SourceWidth { get; set; }
    public double TargetWidth { get; set; }
    public double SourceHeight { get; set; }
    public double TargetHeight { get; set; }
    public int SourceRotation { get; set; }
    public int TargetRotation { get; set; }
}

public sealed class PdfPreflightReport
{
    public bool Valid { get; set; }
    public int SourcePageCount { get; set; }
    public int OutputPageCountExpected { get; set; }
    public int OutputPageCountActual { get; set; }
    public long OutputSizeBytes { get; set; }
    public PdfDocumentMetadata MetadataSource { get; set; } = new();
    public PdfDocumentMetadata MetadataTarget { get; set; } = new();
    public int SourceOutlineCount { get; set; }
    public int TargetOutlineCount { get; set; }
    public int SourceAnnotationCount { get; set; }
    public int TargetAnnotationCount { get; set; }
    public List<GeometryMismatch> GeometryMismatches { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string? FailureReason { get; set; }
}

public sealed class PdfPreflightRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public int? OutputPageCountExpectedOverride { get; set; }
}

public interface IPdfPreflightValidator
{
    Task<PdfPreflightReport> ValidateAsync(string sourcePath, string outputPath, CancellationToken cancellationToken);
    Task<PdfPreflightReport> ValidateAsync(PdfPreflightRequest request, CancellationToken cancellationToken);
}
