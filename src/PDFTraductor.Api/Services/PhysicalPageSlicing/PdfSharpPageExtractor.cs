using Microsoft.Extensions.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace PDFTraductor.Api.Services.PhysicalPageSlicing;

/// <summary>
/// PDFsharp-backed implementation of <see cref="IPdfPageExtractor"/>.
/// <see cref="PdfDocument.ImportPage(PdfDocument, int, int)"/> deep-copies
/// the page dictionary (content stream, resources, fonts, images) into
/// the target document so the resulting minimal PDF retains the original
/// text layer, fonts, images and vector graphics without any re-rendering.
/// </summary>
public sealed class PdfSharpPageExtractor : IPdfPageExtractor
{
    private readonly ILogger<PdfSharpPageExtractor> _logger;

    public PdfSharpPageExtractor(ILogger<PdfSharpPageExtractor> logger)
    {
        _logger = logger;
    }

    public int Extract(string sourcePath, IReadOnlyList<int> pages, string outputPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var keep = (pages is null || pages.Count == 0)
            ? null
            : pages.OrderBy(p => p).ToArray();

        using var source = PdfReader.Open(sourcePath, PdfDocumentOpenMode.Import);
        var total = source.PageCount;
        if (keep is not null)
        {
            foreach (var p in keep)
            {
                if (p < 1 || p > total)
                {
                    throw new ArgumentOutOfRangeException(nameof(pages),
                        $"Requested page {p} is outside the valid range 1..{total} of '{sourcePath}'.");
                }
            }
        }

        using var target = new PdfDocument();
        if (keep is null)
        {
            for (var i = 0; i < source.PageCount; i++)
            {
                target.AddPage(source.Pages[i]);
            }
        }
        else
        {
            foreach (var p in keep)
            {
                target.AddPage(source.Pages[p - 1]);
            }
        }

        var written = target.PageCount;
        target.Save(outputPath);

        _logger.LogDebug(
            "PhysicalSlicingDone Source={Source} Output={Output} KeptPages={Kept} TotalPages={Total} OutputPages={Written}",
            sourcePath, outputPath, keep is null ? total : keep.Length, total, written);
        return written;
    }
}
