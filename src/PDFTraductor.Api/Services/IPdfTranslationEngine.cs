using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services;

public sealed record TranslationOutcome(bool Success, string? ErrorDetail, string? MonoOutputPath);

public interface IPdfTranslationEngine
{
    Task<TranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken);

    void RecomputeAggregates(JobRecord job)
    {
    }
}