using Microsoft.Extensions.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace PDFTraductor.Api.Services.PdfMerging;

public sealed class PdfSharpPdfMerger : IPdfMerger
{
    private readonly ILogger<PdfSharpPdfMerger> _logger;

    public PdfSharpPdfMerger(ILogger<PdfSharpPdfMerger> logger)
    {
        _logger = logger;
    }

    public int Merge(IReadOnlyList<string> sourcePaths, string outputPath)
    {
        return Merge(sourcePaths, outputPath, CancellationToken.None);
    }

    public int Merge(IReadOnlyList<string> sourcePaths, string outputPath, CancellationToken cancellationToken)
    {
        if (sourcePaths is null)
        {
            throw new ArgumentNullException(nameof(sourcePaths));
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        if (sourcePaths.Count == 0)
        {
            throw new PdfMergeException("no_sources", "At least one source PDF is required.");
        }

        var expectedTotalPages = 0;
        for (var i = 0; i < sourcePaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var src = sourcePaths[i];
            if (string.IsNullOrWhiteSpace(src))
            {
                throw new PdfMergeException("invalid_source", $"Source at index {i} has an empty path.");
            }

            if (!File.Exists(src))
            {
                throw new PdfMergeException(
                    "missing_source",
                    $"Source PDF at index {i} does not exist: '{src}'.");
            }

            if (!PdfFileInspector.TryGetPageCount(src, out var pages))
            {
                throw new PdfMergeException(
                    "unreadable_source",
                    $"Source PDF at index {i} could not be opened as a valid PDF: '{src}'.");
            }

            if (pages <= 0)
            {
                throw new PdfMergeException(
                    "empty_source",
                    $"Source PDF at index {i} has no pages: '{src}'.");
            }

            expectedTotalPages += pages;
        }

        var outputFullPath = Path.GetFullPath(outputPath);
        var outputDir = Path.GetDirectoryName(outputFullPath);
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var tempPath = outputFullPath + ".tmp." + Guid.NewGuid().ToString("N") + ".pdf";

        var wrotePages = 0;
        try
        {
            using (var target = new PdfDocument())
            {
                for (var i = 0; i < sourcePaths.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var src = sourcePaths[i]!;
                    using var source = PdfReader.Open(src, PdfDocumentOpenMode.Import);
                    for (var p = 0; p < source.PageCount; p++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        target.AddPage(source.Pages[p]);
                        wrotePages++;
                    }
                }

                target.Save(tempPath);
            }

            if (!PdfFileInspector.TryGetPageCount(tempPath, out var writtenPages))
            {
                throw new PdfMergeException(
                    "output_unreadable",
                    "Merged temporary output could not be opened as a PDF.");
            }

            var writtenSize = PdfFileInspector.GetSizeOrZero(tempPath);
            if (writtenSize <= 0)
            {
                throw new PdfMergeException(
                    "output_empty",
                    "Merged temporary output has zero bytes.");
            }

            if (writtenPages != expectedTotalPages)
            {
                throw new PdfMergeException(
                    "page_count_mismatch",
                    $"Merged output has {writtenPages} pages but expected {expectedTotalPages}.");
            }

            if (File.Exists(outputFullPath))
            {
                File.Delete(outputFullPath);
            }

            File.Move(tempPath, outputFullPath);

            _logger.LogInformation(
                "PdfMergeDone Sources={Sources} Output={Output} Pages={Pages} Bytes={Bytes}",
                sourcePaths.Count,
                outputFullPath,
                writtenPages,
                writtenSize);

            return writtenPages;
        }
        catch (PdfMergeException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            throw new PdfMergeException(
                "merge_failed",
                $"PDF merge failed at page {wrotePages + 1} of expected {expectedTotalPages}: {ex.Message}",
                ex);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
