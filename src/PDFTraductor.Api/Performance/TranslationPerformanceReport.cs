namespace PDFTraductor.Api.Performance;

public sealed class TranslationPerformanceReport
{
    public TranslationPerformanceReport(
        Guid jobId,
        int inputPages,
        int requestedPages,
        bool physicalSlicingEnabled,
        bool physicalSlicingApplied,
        int physicalInputPages,
        int threads,
        bool skipSubsetFonts,
        IReadOnlyDictionary<TranslationPhase, TimeSpan> phaseDurations,
        IReadOnlyDictionary<TranslationPhase, string[]> notes,
        long activeProcessingElapsedMs,
        long translationElapsedMs,
        int completedPages,
        double? averagePagesPerMinute,
        double? averageChunkPagesPerMinute)
    {
        JobId = jobId;
        InputPages = inputPages;
        RequestedPages = requestedPages;
        PhysicalSlicingEnabled = physicalSlicingEnabled;
        PhysicalSlicingApplied = physicalSlicingApplied;
        PhysicalInputPages = physicalInputPages;
        Threads = threads;
        SkipSubsetFonts = skipSubsetFonts;
        PhaseDurations = phaseDurations;
        Notes = notes;
        ActiveProcessingElapsedMs = activeProcessingElapsedMs;
        TranslationElapsedMs = translationElapsedMs;
        CompletedPages = completedPages;
        AveragePagesPerMinute = averagePagesPerMinute;
        AverageChunkPagesPerMinute = averageChunkPagesPerMinute;
    }

    public Guid JobId { get; }
    public int InputPages { get; }
    public int RequestedPages { get; }
    public bool PhysicalSlicingEnabled { get; }
    public bool PhysicalSlicingApplied { get; }
    public int PhysicalInputPages { get; }
    public int Threads { get; }
    public bool SkipSubsetFonts { get; }
    public IReadOnlyDictionary<TranslationPhase, TimeSpan> PhaseDurations { get; }
    public IReadOnlyDictionary<TranslationPhase, string[]> Notes { get; }
    public long ActiveProcessingElapsedMs { get; }
    public long TranslationElapsedMs { get; }
    public int CompletedPages { get; }
    public double? AveragePagesPerMinute { get; }
    public double? AverageChunkPagesPerMinute { get; }

    public TimeSpan GetPhaseOrZero(TranslationPhase phase)
    {
        return PhaseDurations.TryGetValue(phase, out var t) ? t : TimeSpan.Zero;
    }

    public TimeSpan Total => GetPhaseOrZero(TranslationPhase.Total);

    public double? PagesPerMinute
    {
        get
        {
            var minutes = ActiveProcessingElapsedMs / 60000.0;
            if (minutes <= 0) return null;
            if (CompletedPages <= 0) return null;
            return CompletedPages / minutes;
        }
    }
}
