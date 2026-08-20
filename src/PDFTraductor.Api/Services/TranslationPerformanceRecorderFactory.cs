using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Performance;

namespace PDFTraductor.Api.Services;

public interface ITranslationPerformanceRecorderFactory
{
    ITranslationPerformanceRecorder Create(
        Guid jobId,
        int inputPages,
        int requestedPages,
        bool physicalSlicingEnabled,
        int threads,
        bool skipSubsetFonts);
}

public sealed class TranslationPerformanceRecorderFactory : ITranslationPerformanceRecorderFactory
{
    private readonly PerformanceOptions _options;
    private readonly ILoggerFactory _loggerFactory;

    public TranslationPerformanceRecorderFactory(
        IOptions<PerformanceOptions> options,
        ILoggerFactory loggerFactory)
    {
        _options = options.Value;
        _loggerFactory = loggerFactory;
    }

    public ITranslationPerformanceRecorder Create(
        Guid jobId,
        int inputPages,
        int requestedPages,
        bool physicalSlicingEnabled,
        int threads,
        bool skipSubsetFonts)
    {
        if (!_options.EnablePerformanceMetrics)
        {
            return new NoOpPerformanceRecorder();
        }

        var logger = _loggerFactory.CreateLogger<TranslationPerformanceRecorder>();
        return new TranslationPerformanceRecorder(
            jobId,
            inputPages,
            requestedPages,
            physicalSlicingEnabled,
            threads,
            skipSubsetFonts,
            logger);
    }
}

internal sealed class NoOpPerformanceRecorder : ITranslationPerformanceRecorder
{
    public IDisposable BeginPhase(TranslationPhase phase) => new NoOpScope();
    public void RecordNote(TranslationPhase phase, string note) { }
    public void RecordPhysicalSlicing(bool enabled) { }
    public void RecordPhysicalSlicingApplied(bool applied, int physicalInputPages) { }
    public void RecordExecutionOutcome(bool success, string? errorDetail) { }
    public void RecordProgress(int? completedPages, int? requestedPages, double? phaseProgress) { }
    public void RecordActiveProcessing(TimeSpan elapsed) { }
    public void RecordTranslationChunkElapsed(TimeSpan elapsed) { }
    public void RecordAverageChunkPagesPerMinute(double? value) { }
    public TranslationPerformanceReport BuildReport() => new(Guid.Empty, 0, 0, false, false, 0, 0, false,
        new Dictionary<TranslationPhase, TimeSpan>(),
        new Dictionary<TranslationPhase, string[]>(),
        activeProcessingElapsedMs: 0,
        translationElapsedMs: 0,
        completedPages: 0,
        averagePagesPerMinute: null,
        averageChunkPagesPerMinute: null);
    public void Dispose() { }

    private sealed class NoOpScope : IDisposable
    {
        public void Dispose() { }
    }
}
