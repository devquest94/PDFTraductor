using Microsoft.Extensions.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace PDFTraductor.Api.Services.Preflight;

public sealed class PdfPreflightValidator : IPdfPreflightValidator
{
    private const double GeometryTolerance = 1.0;

    private static readonly HashSet<int> ValidRotations = new() { 0, 90, 180, 270 };

    private readonly ILogger<PdfPreflightValidator> _logger;

    public PdfPreflightValidator(ILogger<PdfPreflightValidator> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<PdfPreflightReport> ValidateAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        return ValidateAsync(
            new PdfPreflightRequest
            {
                SourcePath = sourcePath ?? string.Empty,
                OutputPath = outputPath ?? string.Empty
            },
            cancellationToken);
    }

    public Task<PdfPreflightReport> ValidateAsync(PdfPreflightRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var report = new PdfPreflightReport();
        if (request is null)
        {
            report.FailureReason = "Preflight request was null.";
            return Task.FromResult(report);
        }

        var sourcePath = request.SourcePath ?? string.Empty;
        var outputPath = request.OutputPath ?? string.Empty;

        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return Task.FromResult(Fail(report, "Source path is required."));
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return Task.FromResult(Fail(report, "Output path is required."));
        }

        if (!File.Exists(sourcePath))
        {
            return Task.FromResult(Fail(report, $"Source PDF does not exist: '{sourcePath}'."));
        }

        if (!File.Exists(outputPath))
        {
            return Task.FromResult(Fail(report, $"Output PDF does not exist: '{outputPath}'."));
        }

        long outputSize;
        try
        {
            outputSize = new FileInfo(outputPath).Length;
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail(report, $"Could not stat output file: {ex.Message}"));
        }

        report.OutputSizeBytes = outputSize;
        if (outputSize <= 0)
        {
            return Task.FromResult(Fail(report, $"Output PDF has zero bytes: '{outputPath}'."));
        }

        int sourcePages;
        int? actualSourcePages = TryGetPageCount(sourcePath, out var sourceError);
        if (actualSourcePages is null)
        {
            return Task.FromResult(Fail(report, $"Source PDF is not readable: '{sourcePath}' ({sourceError})."));
        }

        sourcePages = actualSourcePages.Value;
        report.SourcePageCount = sourcePages;
        report.OutputPageCountExpected = request.OutputPageCountExpectedOverride ?? sourcePages;

        if (sourcePages <= 0)
        {
            return Task.FromResult(Fail(report, "Source PDF has no pages."));
        }

        var sourceReport = InspectDocument(sourcePath, sourcePages);
        report.MetadataSource = sourceReport.Metadata;
        report.SourceOutlineCount = sourceReport.OutlineCount;
        report.SourceAnnotationCount = sourceReport.AnnotationCount;
        report.Warnings.AddRange(sourceReport.Warnings);

        var actualOutputPages = TryGetPageCount(outputPath, out var outputError);
        if (actualOutputPages is null)
        {
            return Task.FromResult(Fail(report, $"Output PDF is not readable: '{outputPath}' ({outputError})."));
        }

        report.OutputPageCountActual = actualOutputPages.Value;

        if (report.OutputPageCountActual != report.OutputPageCountExpected)
        {
            return Task.FromResult(Fail(report,
                $"Output page count mismatch: expected {report.OutputPageCountExpected}, actual {report.OutputPageCountActual}."));
        }

        var outputReport = InspectDocument(outputPath, report.OutputPageCountActual);
        report.MetadataTarget = outputReport.Metadata;
        report.TargetOutlineCount = outputReport.OutlineCount;
        report.TargetAnnotationCount = outputReport.AnnotationCount;
        report.Warnings.AddRange(outputReport.Warnings);

        try
        {
            using var sourceDoc = PdfReader.Open(sourcePath, PdfDocumentOpenMode.Import);
            using var targetDoc = PdfReader.Open(outputPath, PdfDocumentOpenMode.Import);

            var compareCount = Math.Min(sourceDoc.PageCount, targetDoc.PageCount);
            for (var i = 0; i < compareCount; i++)
            {
                var srcPage = sourceDoc.Pages[i];
                var tgtPage = targetDoc.Pages[i];

                var srcWidth = SafeWidth(srcPage);
                var srcHeight = SafeHeight(srcPage);
                var tgtWidth = SafeWidth(tgtPage);
                var tgtHeight = SafeHeight(tgtPage);
                var srcRotation = SafeRotation(srcPage);
                var tgtRotation = SafeRotation(tgtPage);

                var widthDelta = Math.Abs(srcWidth - tgtWidth);
                var heightDelta = Math.Abs(srcHeight - tgtHeight);
                var rotationDiff = srcRotation != tgtRotation;

                if (widthDelta > GeometryTolerance || heightDelta > GeometryTolerance || rotationDiff)
                {
                    report.GeometryMismatches.Add(new GeometryMismatch
                    {
                        PageIndex = i,
                        SourceWidth = srcWidth,
                        TargetWidth = tgtWidth,
                        SourceHeight = srcHeight,
                        TargetHeight = tgtHeight,
                        SourceRotation = srcRotation,
                        TargetRotation = tgtRotation
                    });

                    if (rotationDiff)
                    {
                        report.Warnings.Add(
                            $"Page {i + 1}: rotation changed from {srcRotation} to {tgtRotation}.");
                    }
                    if (widthDelta > GeometryTolerance || heightDelta > GeometryTolerance)
                    {
                        report.Warnings.Add(
                            $"Page {i + 1}: size changed from {FormatSize(srcWidth, srcHeight)} to {FormatSize(tgtWidth, tgtHeight)}.");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            report.Warnings.Add($"Could not compare per-page geometry: {ex.Message}");
            _logger.LogWarning(ex, "PreflightGeometryComparisonFailed Source={Source} Output={Output}", sourcePath, outputPath);
        }

        report.Valid = true;
        return Task.FromResult(report);
    }

    private static PdfPreflightReport Fail(PdfPreflightReport report, string reason)
    {
        report.Valid = false;
        if (string.IsNullOrEmpty(report.FailureReason))
        {
            report.FailureReason = reason;
        }
        return report;
    }

    private static int? TryGetPageCount(string path, out string error)
    {
        error = string.Empty;
        try
        {
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            if (doc.PageCount <= 0)
            {
                error = "page count is zero";
                return 0;
            }
            return doc.PageCount;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static DocumentInspection InspectDocument(string path, int expectedPages)
    {
        var inspection = new DocumentInspection();
        try
        {
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            inspection.Metadata = ReadMetadata(doc.Info);
            inspection.OutlineCount = SafeReadInt32(() => doc.Outlines?.Count ?? 0, 0, inspection.Warnings, "outlines");
            inspection.AnnotationCount = SumAnnotations(doc, inspection.Warnings);
        }
        catch (Exception ex)
        {
            inspection.Warnings.Add($"Could not inspect '{path}': {ex.Message}");
        }
        return inspection;
    }

    private static PdfDocumentMetadata ReadMetadata(PdfDocumentInformation? info)
    {
        var meta = new PdfDocumentMetadata();
        if (info is null)
        {
            return meta;
        }

        meta.Title = TrimToNull(info.Title);
        meta.Author = TrimToNull(info.Author);
        meta.Subject = TrimToNull(info.Subject);
        meta.Keywords = TrimToNull(info.Keywords);
        return meta;
    }

    private static int SumAnnotations(PdfDocument doc, List<string> warnings)
    {
        try
        {
            var total = 0;
            var pageCount = doc.PageCount;
            for (var i = 0; i < pageCount; i++)
            {
                var page = doc.Pages[i];
                total += SafeReadInt32(() => page.Annotations?.Count ?? 0, 0, warnings, $"page {i + 1} annotations");
            }
            return total;
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not enumerate annotations: {ex.Message}");
            return 0;
        }
    }

    private static int SafeReadInt32(Func<int> read, int fallback, List<string> warnings, string label)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            warnings.Add($"{label} not exposed by PDFsharp ({ex.GetType().Name}).");
            return fallback;
        }
    }

    private static double SafeWidth(PdfPage page)
    {
        if (page is null)
        {
            return 0.0;
        }
        try
        {
            return page.Width.Point;
        }
        catch
        {
            return 0.0;
        }
    }

    private static double SafeHeight(PdfPage page)
    {
        if (page is null)
        {
            return 0.0;
        }
        try
        {
            return page.Height.Point;
        }
        catch
        {
            return 0.0;
        }
    }

    private static int SafeRotation(PdfPage page)
    {
        if (page is null)
        {
            return 0;
        }
        try
        {
            var rotation = page.Rotate;
            return ValidRotations.Contains(rotation) ? rotation : NormalizeRotation(rotation);
        }
        catch
        {
            return 0;
        }
    }

    private static int NormalizeRotation(int rotation)
    {
        var r = rotation % 360;
        if (r < 0) r += 360;
        return r;
    }

    private static string FormatSize(double width, double height)
    {
        return $"{width:0.##}x{height:0.##}pt";
    }

    private static string? TrimToNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return value.Trim();
    }

    private sealed class DocumentInspection
    {
        public PdfDocumentMetadata Metadata { get; set; } = new();
        public int OutlineCount { get; set; }
        public int AnnotationCount { get; set; }
        public List<string> Warnings { get; } = new();
    }
}
