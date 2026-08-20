using System.Diagnostics;

namespace PDFTraductor.Api.Performance;

public interface ITranslationPerformanceRecorder : IDisposable
{
    IDisposable BeginPhase(TranslationPhase phase);
    void RecordNote(TranslationPhase phase, string note);
    void RecordPhysicalSlicing(bool enabled);
    void RecordPhysicalSlicingApplied(bool applied, int physicalInputPages);
    void RecordExecutionOutcome(bool success, string? errorDetail);
    void RecordProgress(int? completedPages, int? requestedPages, double? phaseProgress);
    void RecordActiveProcessing(TimeSpan elapsed);
    void RecordTranslationChunkElapsed(TimeSpan elapsed);
    void RecordAverageChunkPagesPerMinute(double? value);
    TranslationPerformanceReport BuildReport();
}

public sealed class TranslationPerformanceRecorder : ITranslationPerformanceRecorder
{
    private readonly Guid _jobId;
    private readonly int _inputPages;
    private readonly int _requestedPages;
    private bool _physicalSlicingEnabled;
    private readonly int _threads;
    private readonly bool _skipSubsetFonts;
    private readonly Dictionary<TranslationPhase, TimeSpan> _totals = new();
    private readonly object _gate = new();
    private readonly Dictionary<TranslationPhase, List<string>> _notes = new();
    private readonly Stopwatch _totalWatch = Stopwatch.StartNew();
    private readonly ILogger<TranslationPerformanceRecorder> _logger;

    private bool? _physicalSlicingApplied;
    private int _physicalInputPages;
    private bool? _success;
    private string? _errorDetail;
    private int? _completedPages;
    private int? _progressRequestedPages;
    private double? _phaseProgress;
    private long _activeProcessingMs;
    private long _translationElapsedMs;
    private long _accruedTranslationMs;

    public TranslationPerformanceRecorder(
        Guid jobId,
        int inputPages,
        int requestedPages,
        bool physicalSlicingEnabled,
        int threads,
        bool skipSubsetFonts,
        ILogger<TranslationPerformanceRecorder> logger)
    {
        _jobId = jobId;
        _inputPages = inputPages;
        _requestedPages = requestedPages;
        _physicalSlicingEnabled = physicalSlicingEnabled;
        _threads = threads;
        _skipSubsetFonts = skipSubsetFonts;
        _logger = logger;
    }

    public IDisposable BeginPhase(TranslationPhase phase)
    {
        return new PhaseScope(this, phase);
    }

    public void RecordNote(TranslationPhase phase, string note)
    {
        if (string.IsNullOrEmpty(note)) return;
        lock (_gate)
        {
            if (!_notes.TryGetValue(phase, out var list))
            {
                list = new List<string>();
                _notes[phase] = list;
            }
            list.Add(note);
        }
    }

    public void RecordPhysicalSlicing(bool enabled)
    {
        lock (_gate)
        {
            _physicalSlicingEnabled = enabled;
        }
    }

    public void RecordPhysicalSlicingApplied(bool applied, int physicalInputPages)
    {
        lock (_gate)
        {
            _physicalSlicingApplied = applied;
            _physicalInputPages = Math.Max(0, physicalInputPages);
        }
    }

    public void RecordExecutionOutcome(bool success, string? errorDetail)
    {
        lock (_gate)
        {
            _success = success;
            _errorDetail = errorDetail;
        }
    }

    public void RecordProgress(int? completedPages, int? requestedPages, double? phaseProgress)
    {
        lock (_gate)
        {
            if (completedPages.HasValue) _completedPages = completedPages;
            if (requestedPages.HasValue) _progressRequestedPages = requestedPages;
            if (phaseProgress.HasValue) _phaseProgress = phaseProgress;
        }
    }

    public void RecordActiveProcessing(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) return;
        lock (_gate)
        {
            _activeProcessingMs += (long)elapsed.TotalMilliseconds;
        }
    }

    public void RecordTranslationChunkElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) return;
        lock (_gate)
        {
            _accruedTranslationMs += (long)elapsed.TotalMilliseconds;
        }
    }

    internal void Add(TranslationPhase phase, TimeSpan elapsed)
    {
        lock (_gate)
        {
            _totals.TryGetValue(phase, out var existing);
            _totals[phase] = existing + elapsed;
        }
    }

    public TranslationPerformanceReport BuildReport()
    {
        _totalWatch.Stop();
        lock (_gate)
        {
            _translationElapsedMs = _accruedTranslationMs;
            var copy = new Dictionary<TranslationPhase, TimeSpan>(_totals);
            _totals[TranslationPhase.Total] = _totalWatch.Elapsed;
            copy[TranslationPhase.Total] = _totalWatch.Elapsed;
            var notesCopy = _notes.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());

            var activeMinutes = _activeProcessingMs / 60000.0;
            var averagePpm = ThroughputCalculator.PagesPerMinute(_completedPages, activeMinutes);
            var averageChunkPpm = _averageChunkPpm;

            return new TranslationPerformanceReport(
                _jobId,
                _inputPages,
                _requestedPages,
                _physicalSlicingEnabled,
                _physicalSlicingApplied ?? false,
                _physicalInputPages,
                _threads,
                _skipSubsetFonts,
                copy,
                notesCopy,
                _activeProcessingMs,
                _translationElapsedMs,
                _completedPages ?? 0,
                averagePpm,
                averageChunkPpm);
        }
    }

    private double? _averageChunkPpm;

    public void RecordAverageChunkPagesPerMinute(double? value)
    {
        lock (_gate)
        {
            _averageChunkPpm = value;
        }
    }

    public void Dispose()
    {
        var report = BuildReport();
        _logger.LogInformation(
            "[perf] JobId={JobId} InputPages={Input} RequestedPages={Requested} " +
            "PhysicalSlicingEnabled={SliceEnabled} PhysicalSlicingApplied={SliceApplied} PhysicalInputPages={Physical} " +
            "Threads={Threads} SkipSubsetFonts={Skip} " +
            "ResolveExecutable={ResolveExe} ResolvePrompt={ResolvePrompt} BuildArgs={BuildArgs} " +
            "SlicePdf={Slice} StartProcess={Start} Pdf2Zh={Pdf2Zh} OutputDetection={Detect} " +
            "OutputMove={Move} Cleanup={Cleanup} Total={Total} " +
            "ActiveMs={ActiveMs} TranslationMs={TranslationMs} CompletedPages={Completed} " +
            "AveragePagesPerMinute={AvgPpm} AverageChunkPagesPerMinute={AvgChunkPpm} PagesPerMinute={Ppm} " +
            "Success={Success} Error={Error}",
            report.JobId,
            report.InputPages,
            report.RequestedPages,
            report.PhysicalSlicingEnabled,
            report.PhysicalSlicingApplied,
            report.PhysicalInputPages,
            report.Threads,
            report.SkipSubsetFonts,
            FormatMs(report.GetPhaseOrZero(TranslationPhase.ResolveExecutable)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.ResolvePrompt)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.BuildArguments)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.SlicePdf)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.StartProcess)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.Pdf2ZhProcessing)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.OutputDetection)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.OutputMove)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.Cleanup)),
            FormatMs(report.GetPhaseOrZero(TranslationPhase.Total)),
            report.ActiveProcessingElapsedMs,
            report.TranslationElapsedMs,
            report.CompletedPages,
            FormatNullable(report.AveragePagesPerMinute),
            FormatNullable(report.AverageChunkPagesPerMinute),
            FormatNullable(report.PagesPerMinute),
            _success,
            _errorDetail ?? "");
    }

    private static string FormatNullable(double? value) => value.HasValue ? value.Value.ToString("F2") : "n/a";

    private static string FormatMs(TimeSpan t) => $"{(int)t.TotalMilliseconds}ms";

    private sealed class PhaseScope : IDisposable
    {
        private readonly TranslationPerformanceRecorder _owner;
        private readonly TranslationPhase _phase;
        private readonly Stopwatch _watch = Stopwatch.StartNew();

        public PhaseScope(TranslationPerformanceRecorder owner, TranslationPhase phase)
        {
            _owner = owner;
            _phase = phase;
        }

        public void Dispose()
        {
            _watch.Stop();
            _owner.Add(_phase, _watch.Elapsed);
        }
    }
}
