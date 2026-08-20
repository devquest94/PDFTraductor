using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;

namespace PDFTraductor.Api.Services.PhysicalPageSlicing;

public sealed class PhysicalPageSlicingService
{
    private readonly IPdfPageExtractor _extractor;
    private readonly PdfTranslationOptions _options;
    private readonly IJobsPathGuard _jobsGuard;
    private readonly ILogger<PhysicalPageSlicingService> _logger;

    public PhysicalPageSlicingService(
        IPdfPageExtractor extractor,
        IOptions<PdfTranslationOptions> options,
        IJobsPathGuard jobsGuard,
        ILogger<PhysicalPageSlicingService> logger)
    {
        _extractor = extractor;
        _options = options.Value;
        _jobsGuard = jobsGuard;
        _logger = logger;
    }

    /// <summary>
    /// Returns the path to a PDF suitable for handing to pdf2zh. Behaviour
    /// matrix:
    ///
    ///   pages is null/empty                           -> no slicing (full doc).
    ///   PdfTranslation:EnablePhysicalPageSlicing=false  -> no slicing.
    ///   parsed range equals the full document           -> no slicing.
    ///   parsed range is a strict subset                  -> slice.
    ///   out-of-range pages                               -> ArgumentException.
    /// </summary>
    /// <param name="jobId">Used to namespace the temporary sliced file.</param>
    /// <param name="sourcePath">Absolute path to the input PDF.</param>
    /// <param name="pages">User-facing page-range string, or null for "whole doc".</param>
    /// <param name="totalPages">
    /// Total page count of the source PDF. The engine reads this once and
    /// passes it in so the slicer does not have to re-open the file.
    /// </param>
    public PhysicalSlicingDecision Resolve(
        Guid jobId,
        string sourcePath,
        string? pages,
        int totalPages)
    {
        if (string.IsNullOrWhiteSpace(pages))
        {
            // No -p means the user wants the whole document; -p is redundant.
            return new PhysicalSlicingDecision(
                Sliced: false,
                RemovePageArgument: true,
                ResolvedPages: Array.Empty<int>(),
                InputPathForPdf2Zh: sourcePath,
                OriginalInputPath: sourcePath,
                JobId: jobId,
                Explanation: "no pages string was supplied; full document will be translated.");
        }

        if (!_options.EnablePhysicalPageSlicing)
        {
            // Slicing is disabled but the user provided a pages subset. We must
            // keep -p so pdf2zh only translates the requested pages.
            return new PhysicalSlicingDecision(
                Sliced: false,
                RemovePageArgument: false,
                ResolvedPages: Array.Empty<int>(),
                InputPathForPdf2Zh: sourcePath,
                OriginalInputPath: sourcePath,
                JobId: jobId,
                Explanation: "EnablePhysicalPageSlicing is false; pdf2zh will receive the full document with -p.");
        }

        if (totalPages <= 0)
        {
            return PhysicalSlicingDecision.NoSlicing(jobId, sourcePath,
                "Total page count is unknown; falling back to the full document.");
        }

        IReadOnlyList<int> resolved;
        try
        {
            resolved = PageRangeParser.Parse(pages);
        }
        catch (FormatException ex)
        {
            throw new FormatException(
                $"Invalid pages string '{pages}' for slicing: {ex.Message}", ex);
        }

        if (resolved.Count == 0)
        {
            return PhysicalSlicingDecision.NoSlicing(jobId, sourcePath,
                "Parsed page range was empty.");
        }

        // Validate range bounds.
        foreach (var p in resolved)
        {
            if (p < 1 || p > totalPages)
            {
                throw new ArgumentOutOfRangeException(nameof(pages),
                    $"Requested page {p} is outside the valid range 1..{totalPages} of '{sourcePath}'.");
            }
        }

        // Fast path: the requested range covers the entire document.
        if (IsFullDocumentRange(resolved, totalPages))
        {
            // The full-document path still needs to flag RemovePageArgument=true
            // so the engine strips the redundant -p. The user only sees
            // "no slicing happened" in the decision summary.
            return new PhysicalSlicingDecision(
                Sliced: false,
                RemovePageArgument: true,
                ResolvedPages: resolved,
                InputPathForPdf2Zh: sourcePath,
                OriginalInputPath: sourcePath,
                JobId: jobId,
                Explanation: $"Parsed range covers all {totalPages} pages; no slicing needed.");
        }

        var workDir = Path.Combine(_jobsGuard.Combine(jobId.ToString("N")), "work");
        Directory.CreateDirectory(workDir);
        var slicedPath = Path.Combine(workDir, "input-slice.pdf");

        var written = _extractor.Extract(sourcePath, resolved, slicedPath);
        _logger.LogInformation(
            "[Job {JobId}] PhysicalSliceDone. Source={Source} Sliced={Sliced} Kept={Kept} OutputPages={Pages}",
            jobId, sourcePath, slicedPath, resolved.Count, written);

        return new PhysicalSlicingDecision(
            Sliced: true,
            RemovePageArgument: true,
            ResolvedPages: resolved,
            InputPathForPdf2Zh: slicedPath,
            OriginalInputPath: sourcePath,
            JobId: jobId,
            Explanation: $"Extracted {written} of the original pages into a minimal PDF.");
    }

    /// <summary>
    /// A range is "full document" if it contains every page exactly once
    /// (no duplicates, no gaps, no extra pages). This is the fast-path
    /// trigger: the engine receives the unmodified source, no slicing work
    /// is done and pdf2zh does not see `-p`.
    /// </summary>
    private static bool IsFullDocumentRange(IReadOnlyList<int> resolved, int totalPages)
    {
        if (resolved.Count != totalPages) return false;
        for (var i = 0; i < resolved.Count; i++)
        {
            if (resolved[i] != i + 1) return false;
        }
        return true;
    }
}

public sealed record PhysicalSlicingDecision(
    bool Sliced,
    bool RemovePageArgument,
    IReadOnlyList<int> ResolvedPages,
    string InputPathForPdf2Zh,
    string OriginalInputPath,
    Guid JobId,
    string Explanation)
{
    public static PhysicalSlicingDecision NoSlicing(Guid jobId, string sourcePath, string explanation)
        => new(false, true, Array.Empty<int>(), sourcePath, sourcePath, jobId, explanation);

    public static PhysicalSlicingDecision SlicedInto(
        Guid jobId,
        string originalPath,
        string slicedPath,
        IReadOnlyList<int> resolvedPages,
        string explanation)
        => new(true, true, resolvedPages, slicedPath, originalPath, jobId, explanation);
}
