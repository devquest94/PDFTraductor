using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services;

public sealed record SinglePdfTranslationOutcome(
    bool Success,
    string? ErrorDetail,
    string? MonoOutputPath,
    int? PagesCompletedObserved,
    double? LastObservedPhaseProgress,
    long? OutputSizeBytes,
    long? PeakWorkingSetMb,
    long? CpuTimeMs,
    int? ExitCode);

public interface ISinglePdfTranslationEngine
{
    Task<SinglePdfTranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken);
}
