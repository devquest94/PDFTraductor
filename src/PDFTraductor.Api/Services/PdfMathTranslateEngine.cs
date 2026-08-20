using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Performance;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Progress;
using PDFTraductor.Api.Services.Subprocess;

namespace PDFTraductor.Api.Services;


public sealed class PdfMathTranslateEngine : IPdfTranslationEngine, ISinglePdfTranslationEngine
{
    /// <summary>
    /// Minimum heartbeat interval, in seconds. Values below this are clamped
    /// before scheduling so a misconfigured <see cref="PdfTranslationOptions.ProgressHeartbeatSeconds"/>
    /// cannot flood the log every second.
    /// </summary>
    public const int MinimumHeartbeatSeconds = 5;

    private readonly PdfTranslationOptions _pdfOptions;
    private readonly MiniMaxOptions _miniMaxOptions;
    private readonly IJobsPathGuard _jobsGuard;
    private readonly IPdfArgumentBuilder _argumentBuilder;
    private readonly ILogger<PdfMathTranslateEngine> _logger;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly ISensitiveValueProvider _secrets;
    private readonly IPdf2ZhExecutableResolver _executableResolver;
    private readonly IPromptPathResolver _promptPathResolver;
    private readonly PhysicalPageSlicingService _slicingService;
    private readonly ITranslationPerformanceRecorderFactory _recorderFactory;
    private readonly ISubprocessStartInfoFactory _subprocessFactory;
    private readonly IProviderLoadSignalClassifier _loadSignalClassifier;
    private readonly IProviderLoadCoordinator _loadCoordinator;
    private readonly IProviderLoadEventRecorder _loadEventRecorder;
    private readonly TimeProvider _timeProvider;

    public PdfMathTranslateEngine(
        IOptions<PdfTranslationOptions> pdfOptions,
        IOptions<MiniMaxOptions> miniMaxOptions,
        IJobsPathGuard jobsGuard,
        IPdfArgumentBuilder argumentBuilder,
        ILogger<PdfMathTranslateEngine> logger,
        IHostEnvironment hostEnvironment,
        ISensitiveValueProvider secrets,
        IPdf2ZhExecutableResolver executableResolver,
        IPromptPathResolver promptPathResolver,
        PhysicalPageSlicingService slicingService,
        ITranslationPerformanceRecorderFactory recorderFactory,
        ISubprocessStartInfoFactory subprocessFactory,
        IProviderLoadSignalClassifier? loadSignalClassifier = null,
        IProviderLoadCoordinator? loadCoordinator = null,
        IProviderLoadEventRecorder? loadEventRecorder = null,
        TimeProvider? timeProvider = null)
    {
        _pdfOptions = pdfOptions.Value;
        _miniMaxOptions = miniMaxOptions.Value;
        _jobsGuard = jobsGuard;
        _argumentBuilder = argumentBuilder;
        _logger = logger;
        _hostEnvironment = hostEnvironment;
        _secrets = secrets;
        _executableResolver = executableResolver;
        _promptPathResolver = promptPathResolver;
        _slicingService = slicingService;
        _recorderFactory = recorderFactory;
        _subprocessFactory = subprocessFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _loadSignalClassifier = loadSignalClassifier ?? new ProviderLoadSignalClassifier();
        _loadCoordinator = loadCoordinator ?? new ProviderLoadCoordinator(_timeProvider);
        _loadEventRecorder = loadEventRecorder ?? new ProviderLoadEventRecorder();
    }

    public async Task<TranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
    {
        var single = await RunSingleAsync(job, fields, cancellationToken);
        return new TranslationOutcome(single.Success, single.ErrorDetail, single.MonoOutputPath);
    }

    Task<SinglePdfTranslationOutcome> ISinglePdfTranslationEngine.RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
    {
        return RunSingleAsync(job, fields, cancellationToken);
    }

    public async Task<SinglePdfTranslationOutcome> RunSingleAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
    {
        if (job is null)
        {
            throw new ArgumentNullException(nameof(job));
        }

        _pdfOptions.Validate();
        fields.SkipSubsetFonts = _pdfOptions.SkipSubsetFonts;
        fields.Threads = _pdfOptions.Threads;

        if (!fields.PreparedInput)
        {
            var outDir = _jobsGuard.Combine(job.Id.ToString("N"), "out");
            Directory.CreateDirectory(outDir);
            fields.OutputDirectory = outDir;
        }

        var totalInputPages = TryGetPdfPageCount(fields.PreparedInput && !string.IsNullOrEmpty(fields.InputPath)
            ? fields.InputPath
            : job.InputFilePath);
        var requestedPages = ParseRequestedPageCount(fields.Pages);

        var recorder = _recorderFactory.Create(
            jobId: job.Id,
            inputPages: totalInputPages,
            requestedPages: requestedPages,
            physicalSlicingEnabled: _pdfOptions.EnablePhysicalPageSlicing,
            threads: _pdfOptions.Threads,
            skipSubsetFonts: _pdfOptions.SkipSubsetFonts);

        using (recorder)
        {
            return await RunAsyncCore(job, fields, totalInputPages, requestedPages, recorder, cancellationToken);
        }
    }

    private async Task<SinglePdfTranslationOutcome> RunAsyncCore(
        JobRecord job,
        TranslationRequestFields fields,
        int totalInputPages,
        int requestedPages,
        ITranslationPerformanceRecorder recorder,
        CancellationToken cancellationToken)
    {
        var outDir = fields.OutputDirectory;
        if (string.IsNullOrEmpty(outDir))
        {
            return new SinglePdfTranslationOutcome(false, "Output directory is required.", null, null, null, null, null, null, null);
        }
        Directory.CreateDirectory(outDir!);

        string resolvedPromptPath;
        PhysicalSlicingDecision slicingDecision;
        bool preparedInput = fields.PreparedInput;
        using (recorder.BeginPhase(TranslationPhase.PrepareInput))
        {
            try
            {
                resolvedPromptPath = _promptPathResolver.Resolve(fields.PromptPath, _hostEnvironment.ContentRootPath);
            }
            catch (FileNotFoundException ex)
            {
                _logger.LogError(ex, "PromptResolutionFailed {JobId}", job.Id);
                return new SinglePdfTranslationOutcome(false, ex.Message, null, null, null, null, null, null, null);
            }
            fields.PromptPath = resolvedPromptPath;
        }

        using (recorder.BeginPhase(TranslationPhase.SlicePdf))
        {
            if (preparedInput && !string.IsNullOrEmpty(fields.InputPath))
            {
                slicingDecision = new PhysicalSlicingDecision(
                    Sliced: true,
                    RemovePageArgument: true,
                    ResolvedPages: Array.Empty<int>(),
                    InputPathForPdf2Zh: fields.InputPath,
                    OriginalInputPath: job.InputFilePath,
                    JobId: job.Id,
                    Explanation: "Prepared input supplied by chunked engine; slicer skipped.");
                fields.Pages = null;
            }
            else
            {
                slicingDecision = _slicingService.Resolve(job.Id, job.InputFilePath, fields.Pages, totalInputPages);
                fields.InputPath = slicingDecision.InputPathForPdf2Zh;
                if (slicingDecision.RemovePageArgument)
                {
                    fields.Pages = null;
                }
            }
        }

        var physicalInputPages = fields.PhysicalInputPages
            ?? (slicingDecision.Sliced
                ? slicingDecision.ResolvedPages.Count
                : TryGetPdfPageCount(fields.InputPath));
        recorder.RecordPhysicalSlicing(_pdfOptions.EnablePhysicalPageSlicing);
        recorder.RecordPhysicalSlicingApplied(slicingDecision.Sliced, physicalInputPages);

        // Phase 2: build the command line.
        IReadOnlyList<string> arguments;
        using (recorder.BeginPhase(TranslationPhase.BuildArguments))
        {
            arguments = _argumentBuilder.BuildArguments(fields);
        }

        // Phase 3: locate the executable.
        string executable;
        using (recorder.BeginPhase(TranslationPhase.ResolveExecutable))
        {
            executable = ResolveExecutable(_pdfOptions.Pdf2ZhExecutable);
            _logger.LogInformation(
                "[Job {JobId}] CommandBuilt. Executable={Exe} Args={Args}",
                job.Id,
                Path.GetFileName(executable),
                SafeArgsForLog(arguments));
        }

        // Record the per-job perf summary upfront so it appears in logs even
        // if pdf2zh hangs and we hit the timeout path.
        _logger.LogInformation(
            "[Job {JobId}][perf-config] InputPages={Input} RequestedPages={Requested} " +
            "PhysicalSlicingEnabled={SliceEnabled} PhysicalSlicingApplied={SliceApplied} PhysicalInputPages={Physical} SkipSubsetFonts={Skip} Threads={Threads}",
            job.Id,
            totalInputPages,
            requestedPages,
            _pdfOptions.EnablePhysicalPageSlicing ? "True" : "False",
            slicingDecision.Sliced ? "True" : "False",
            physicalInputPages,
            _pdfOptions.SkipSubsetFonts ? "True" : "False",
            _pdfOptions.Threads);

        var startInfo = _subprocessFactory.Build(executable, arguments);

        var stdoutBuffer = new BoundedLineBuffer(_pdfOptions.MaxCapturedStdoutLines);
        var stderrBuffer = new BoundedLineBuffer(_pdfOptions.MaxCapturedStderrLines);
        var stdoutDedup = new LastLineDedup();
        var stderrDedup = new LastLineDedup();

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        var progressState = new ProgressState();
        var progressReporter = fields.ProgressReporter;
        process.OutputDataReceived += (_, e) =>
            HandleStdoutLine(job.Id, e.Data, stdoutBuffer, stdoutDedup, progressState, progressReporter);
        process.ErrorDataReceived += (_, e) =>
            HandleStderrLine(job.Id, e.Data, stderrBuffer, stderrDedup, progressState, progressReporter);

        var sw = Stopwatch.StartNew();
        var cpu = new CpuTracker();

        try
        {
            bool started;
            using (recorder.BeginPhase(TranslationPhase.StartProcess))
            {
                started = process.Start();
                if (!started)
                {
                    return new SinglePdfTranslationOutcome(false, "pdf2zh failed to start.", null, null, null, null, null, null, null);
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var metrics = new RealProcessMetrics(process);
                _logger.LogInformation(
                    "[Job {JobId}][pdf2zh] Started. PID={Pid} Executable={Exe} WorkingDirectory={Wd} PhysicalInput={Physical} Languages={Src}->{Dst} Service={S} Threads={T} Model={Model} BaseUrl={BaseUrl}",
                    job.Id,
                    process.Id,
                    Path.GetFileName(executable),
                    startInfo.WorkingDirectory,
                    slicingDecision.Sliced ? slicingDecision.ResolvedPages.Count.ToString() : "<all>",
                    fields.SourceLanguage,
                    fields.TargetLanguage,
                    fields.Service,
                    fields.Threads,
                    _secrets.GetMiniMaxModel(),
                    _miniMaxOptions.BaseUrl);
            }

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var heartbeatInterval = TimeSpan.FromSeconds(Math.Max(MinimumHeartbeatSeconds, _pdfOptions.ProgressHeartbeatSeconds));
            var heartbeatContext = new HeartbeatContext(
                fields.ChunkContext,
                () => progressState.PagesCompleted);
            var heartbeatTask = RunHeartbeatLoopAsync(
                new RealProcessMetrics(process), sw, cpu, job.Id, _logger, heartbeatInterval, heartbeatCts.Token, heartbeatContext);

            int exitCode;
            using (recorder.BeginPhase(TranslationPhase.Pdf2ZhProcessing))
            {
                try
                {
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    linkedCts.CancelAfter(TimeSpan.FromMinutes(_pdfOptions.ProcessTimeoutMinutes));

                    try
                    {
                        await process.WaitForExitAsync(linkedCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        TryKill(process);
                        _logger.LogWarning(
                            "[Job {JobId}][pdf2zh] Killing process tree. Reason={Reason} Elapsed={Elapsed} PID={Pid}",
                            job.Id,
                            linkedCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                                ? "timeout"
                                : "cancellation",
                            ElapsedFormat.Format(sw.Elapsed),
                            process.Id);

                        var detail = linkedCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                            ? $"pdf2zh timed out after {_pdfOptions.ProcessTimeoutMinutes} minutes."
                            : "Translation was cancelled.";

                        var peakRssAtTimeout = SafeLong(() => process.PeakWorkingSet64);
                        var totalCpuAtTimeout = SafeTimeSpan(() => process.TotalProcessorTime);
                        var exitCodeAtTimeout = TryReadExitCodeSafely(process);
                        recorder.RecordExecutionOutcome(false, detail);
                        return BuildTimeoutOutcome(
                            detail,
                            progressState.PagesCompleted,
                            progressState.LastPercent,
                            peakRssAtTimeout,
                            totalCpuAtTimeout,
                            exitCodeAtTimeout);
                    }
                }
                finally
                {
                    heartbeatCts.Cancel();
                    try { await heartbeatTask; } catch { /* ignore */ }
                }

                process.WaitForExit();
                exitCode = process.ExitCode;
            }

            var peakRss = SafeLong(() => process.PeakWorkingSet64);
            var totalCpu = SafeTimeSpan(() => process.TotalProcessorTime);

            _logger.LogInformation(
                "[Job {JobId}][pdf2zh] Exited. PID={Pid} ExitCode={ExitCode} Elapsed={Elapsed} CPU={Cpu:F2}s PeakRAM={Peak}MB stdout_lines={Stdout} stderr_lines={Stderr}",
                job.Id,
                process.Id,
                exitCode,
                ElapsedFormat.Format(sw.Elapsed),
                totalCpu.TotalSeconds,
                peakRss / (1024 * 1024),
                stdoutBuffer.LineCount,
                stderrBuffer.LineCount);

            recorder.RecordExecutionOutcome(exitCode == 0, exitCode == 0 ? null : $"pdf2zh ExitCode={exitCode}");

            if (exitCode != 0)
            {
                var tail = stderrBuffer.SnapshotTail(50);
                if (string.IsNullOrWhiteSpace(tail))
                {
                    tail = stdoutBuffer.SnapshotTail(20);
                }
                var detail = $"pdf2zh exited with code {exitCode}. Elapsed={ElapsedFormat.Format(sw.Elapsed)} Last output:\n{tail}".Trim();
                return new SinglePdfTranslationOutcome(false, detail, null, progressState.PagesCompleted, progressState.LastPercent, null, peakRss / (1024 * 1024), (long)totalCpu.TotalMilliseconds, exitCode);
            }

            string inputBase = Path.GetFileNameWithoutExtension(job.InputFilePath);
            string monoPath;
            using (recorder.BeginPhase(TranslationPhase.OutputDetection))
            {
#pragma warning disable CS8600
                monoPath = FindMonoPdf(outDir!, inputBase!);
#pragma warning restore CS8600
                if (monoPath is null)
                {
                    var tail = stdoutBuffer.SnapshotTail(20);
                    return new SinglePdfTranslationOutcome(false,
                        $"pdf2zh succeeded but the -mono.pdf output was not found in '{outDir}'. Last stdout:\n{tail}",
                        null, progressState.PagesCompleted, progressState.LastPercent, null, peakRss / (1024 * 1024), (long)totalCpu.TotalMilliseconds, exitCode);
                }
            }

            var outputSize = SafeLong(() => new FileInfo(monoPath!).Length);
            _logger.LogInformation(
                "[Job {JobId}] OutputDetected: {Mono}", job.Id, Path.GetFileName(monoPath));

            return new SinglePdfTranslationOutcome(true, null, monoPath, progressState.PagesCompleted, progressState.LastPercent, outputSize, peakRss / (1024 * 1024), (long)totalCpu.TotalMilliseconds, exitCode);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            recorder.RecordExecutionOutcome(false, ex.Message);
            return new SinglePdfTranslationOutcome(false,
                $"Could not execute pdf2zh ({ex.Message}). Is it installed and on PATH?", null, null, null, null, null, null, null);
        }
        catch (Exception ex)
        {
            TryKill(process);
            var detail = $"Unexpected error: {ex.Message}";
            recorder.RecordExecutionOutcome(false, detail);
            _logger.LogError(ex,
                "[Job {JobId}] EngineThrew. PID={Pid} Elapsed={Elapsed}",
                job.Id, SafeInt(() => process.Id), ElapsedFormat.Format(sw.Elapsed));
            return new SinglePdfTranslationOutcome(false, detail, null, null, null, null, null, null, null);
        }
    }

    private static int TryGetPdfPageCount(string path)
    {
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            return doc.PageCount;
        }
        catch
        {
            return 0;
        }
    }

    private static int ParseRequestedPageCount(string? pages)
    {
        if (string.IsNullOrWhiteSpace(pages)) return 0;
        try
        {
            return PageRangeParser.Parse(pages).Count;
        }
        catch
        {
            return 0;
        }
    }

    private void HandleStdoutLine(Guid jobId, string? data, BoundedLineBuffer buffer, LastLineDedup dedup, ProgressState progressState, Action<Pdf2ZhProgressSample>? callback)
    {
        if (string.IsNullOrEmpty(data)) return;
        var line = data.TrimEnd('\r');
        if (line.Length == 0) return;

        buffer.Append(line);
        UpdateProgress(progressState, line, callback);

        ClassifyAndReport(jobId, line);

        if (!_pdfOptions.StreamPdf2ZhOutputToConsole) return;
        if (!dedup.ShouldEmit(line)) return;

        _logger.LogInformation("[Job {JobId}][pdf2zh][stdout] {Line}", jobId, line);

        TryLogPhaseProgress(jobId, line);
    }

    private void HandleStderrLine(Guid jobId, string? data, BoundedLineBuffer buffer, LastLineDedup dedup, ProgressState progressState, Action<Pdf2ZhProgressSample>? callback)
    {
        if (string.IsNullOrEmpty(data)) return;
        var line = data.TrimEnd('\r');
        if (line.Length == 0) return;

        buffer.Append(line);
        UpdateProgress(progressState, line, callback);

        ClassifyAndReport(jobId, line);

        if (!_pdfOptions.StreamPdf2ZhOutputToConsole) return;
        if (!dedup.ShouldEmit(line)) return;

        switch (StdErrSeverity.Classify(line))
        {
            case StdErrSeverity.Level.Error:
                _logger.LogError("[Job {JobId}][pdf2zh][stderr] {Line}", jobId, line);
                break;
            case StdErrSeverity.Level.Warning:
                _logger.LogWarning("[Job {JobId}][pdf2zh][stderr] {Line}", jobId, line);
                break;
            default:
                _logger.LogInformation("[Job {JobId}][pdf2zh][stderr] {Line}", jobId, line);
                break;
        }

        TryLogPhaseProgress(jobId, line);
    }

    private void TryLogPhaseProgress(Guid jobId, string line)
    {
        var percent = TryExtractPercent(line);
        if (percent.HasValue)
        {
            _logger.LogInformation(
                "[Job {JobId}][pdf2zh][progress] PhaseProgress={Percent:F1}%", jobId, percent.Value);
        }
    }

    public static double? TryExtractPercent(string line)
    {
        return Pdf2ZhProgressParser.TryExtractPercent(line);
    }

    private void ClassifyAndReport(Guid jobId, string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }
        ClassifyAndReport(jobId, line, _loadSignalClassifier, _loadCoordinator, _loadEventRecorder, _timeProvider.GetUtcNow().UtcDateTime);
    }

    internal static ProviderLoadSignalKind? ClassifyAndReport(
        Guid jobId,
        string line,
        IProviderLoadSignalClassifier classifier,
        IProviderLoadCoordinator coordinator,
        IProviderLoadEventRecorder recorder,
        DateTime utcNow)
    {
        if (classifier is null) throw new ArgumentNullException(nameof(classifier));
        if (coordinator is null) throw new ArgumentNullException(nameof(coordinator));
        if (recorder is null) throw new ArgumentNullException(nameof(recorder));
        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        var kind = classifier.Classify(line);
        if (kind == ProviderLoadSignalKind.None)
        {
            return null;
        }

        coordinator.Report(kind, utcNow);
        recorder.RecordSignal(jobId, kind, utcNow);
        return kind;
    }

    private static void UpdateProgress(ProgressState state, string line, Action<Pdf2ZhProgressSample>? callback)
    {
        if (state is null || string.IsNullOrEmpty(line)) return;
        try
        {
            if (Pdf2ZhProgressParser.TryParse(line, out var sample))
            {
                if (sample.Current.HasValue && sample.Current.Value > 0)
                {
                    var newCurrent = (int)Math.Min(int.MaxValue, sample.Current.Value);
                    if (!state.PagesCompleted.HasValue || newCurrent > state.PagesCompleted.Value)
                    {
                        state.PagesCompleted = newCurrent;
                    }
                }
                if (sample.Percent.HasValue)
                {
                    state.LastPercent = sample.Percent.Value;
                }

                if (callback is not null)
                {
                    try { callback(sample); }
                    catch { /* swallow: reader pipeline must not be disrupted */ }
                }
            }
            else
            {
                var percent = TryExtractPercent(line);
                if (percent.HasValue)
                {
                    state.LastPercent = percent.Value;
                    if (callback is not null)
                    {
                        try { callback(new Pdf2ZhProgressSample(percent, null, null)); }
                        catch { /* swallow */ }
                    }
                }
            }
        }
        catch
        {
        }
    }

    internal sealed class ProgressState
    {
        public int? PagesCompleted;
        public double? LastPercent;
    }

    internal static ProgressState CreateProgressState() => new();

    internal static int? GetObservedCompletedPages(ProgressState state) => state?.PagesCompleted;

    internal static void UpdateProgressForTesting(ProgressState state, string line, Action<Pdf2ZhProgressSample>? callback)
        => UpdateProgress(state, line, callback);

    public sealed record HeartbeatContext(
        ChunkProgressContext? Chunk,
        Func<int?> ObservedCompletedPagesAccessor);

    /// <summary>
    /// Periodically logs the subprocess metrics as long as pdf2zh is alive.
    /// Exposed as <c>internal static</c> so the dedicated observability
    /// tests can exercise it deterministically with a fake
    /// <see cref="IProcessMetrics"/> instead of a real OS process. The
    /// caller is responsible for clamping the interval; the heartbeat
    /// itself just sleeps <paramref name="interval"/>.
    /// </summary>
    internal static async Task RunHeartbeatLoopAsync(
        IProcessMetrics metrics,
        Stopwatch sw,
        CpuTracker cpuTracker,
        Guid jobId,
        ILogger logger,
        TimeSpan interval,
        CancellationToken token,
        HeartbeatContext? context = null)
    {
        var localCpu = new CpuTracker();

        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(interval, token); }
            catch (OperationCanceledException) { return; }

            bool alive;
            TimeSpan elapsed;
            TimeSpan currentCpu;
            TimeSpan cpuDelta;
            long memBytes;
            long peakBytes;
            try
            {
                alive = !metrics.HasExited;
                elapsed = sw.Elapsed;
                currentCpu = metrics.TotalProcessorTime;
                cpuDelta = localCpu.UpdateAndDelta(currentCpu);
                memBytes = metrics.WorkingSet64;
                peakBytes = metrics.PeakWorkingSet64;
            }
            catch
            {
                return;
            }

            if (!alive) return;

            var memMB = memBytes / (1024 * 1024);
            var peakMB = peakBytes / (1024 * 1024);

            var observed = SafeReadInt(context?.ObservedCompletedPagesAccessor);
            var chunkIndex = context?.Chunk?.ChunkIndex;
            var totalChunks = context?.Chunk?.TotalChunks;
            var chunkRequestedPages = context?.Chunk?.RequestedPages ?? 0;
            var overallProgress = ComputeOverallProgress(
                observed,
                chunkIndex,
                totalChunks,
                chunkRequestedPages);

            if (context?.Chunk is not null)
            {
                logger.LogInformation(
                    "[Job {JobId}][pdf2zh][heartbeat] ChunkIndex={ChunkIndex} TotalChunks={TotalChunks} " +
                    "CompletedPages={Completed} RequestedPages={Requested} OverallProgress={Overall:F2}% " +
                    "PID={Pid} Elapsed={Elapsed} CPU={Cpu:F2}s CpuDelta={Delta:F2}s RAM={Ram}MB PeakRAM={Peak}MB Alive={Alive}",
                    jobId,
                    chunkIndex,
                    totalChunks,
                    observed,
                    chunkRequestedPages,
                    overallProgress,
                    metrics.Pid,
                    ElapsedFormat.Format(elapsed),
                    currentCpu.TotalSeconds,
                    cpuDelta.TotalSeconds,
                    memMB,
                    peakMB,
                    alive);
            }
            else
            {
                logger.LogInformation(
                    "[Job {JobId}][pdf2zh][heartbeat] PID={Pid} Elapsed={Elapsed} CPU={Cpu:F2}s CpuDelta={Delta:F2}s RAM={Ram}MB PeakRAM={Peak}MB Alive={Alive}",
                    jobId,
                    metrics.Pid,
                    ElapsedFormat.Format(elapsed),
                    currentCpu.TotalSeconds,
                    cpuDelta.TotalSeconds,
                    memMB,
                    peakMB,
                    alive);
            }

            // Touch the caller's tracker so its state is aligned with our
            // observation (kept for symmetry with the engine's own CpuTracker).
            _ = cpuTracker;
        }
    }

    private static int? SafeReadInt(Func<int?>? accessor)
    {
        if (accessor is null) return null;
        try { return accessor(); }
        catch { return null; }
    }

    private static double ComputeOverallProgress(int? observed, int? chunkIndex, int? totalChunks, int requestedPages)
    {
        if (requestedPages <= 0) return 0.0;
        var clamped = Math.Max(0, observed ?? 0);
        var totalClamped = Math.Max(0, Math.Min(clamped, requestedPages));
        return Math.Round(100.0 * totalClamped / requestedPages, 2);
    }

    private static int SafeInt(Func<int> read)
    {
        try { return read(); } catch { return -1; }
    }

    private static long SafeLong(Func<long> read)
    {
        try { return read(); } catch { return 0L; }
    }

    private static TimeSpan SafeTimeSpan(Func<TimeSpan> read)
    {
        try { return read(); } catch { return TimeSpan.Zero; }
    }

    private static int? TryReadExitCodeSafely(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return process.ExitCode;
            }
        }
        catch
        {
        }
        return null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private string ResolveExecutable(string configured)
    {
        var resolution = _executableResolver.Resolve();
        if (resolution.Found && !string.IsNullOrEmpty(resolution.ResolvedPath))
        {
            return resolution.ResolvedPath;
        }

        throw new FileNotFoundException($"pdf2zh executable could not be resolved. {resolution.Explanation}");
    }

    /// <summary>
    /// Builds the environment dictionary that is given to the pdf2zh subprocess.
    /// With the <c>-s openailiked</c> service, pdf2zh v1.9.11 reads the
    /// MiniMax credentials from the OpenAI-compatible variable names:
    ///
    ///   OPENAILIKED_API_KEY
    ///   OPENAILIKED_MODEL
    ///   OPENAILIKED_BASE_URL
    ///
    /// The legacy <c>MINIMAX_API_KEY</c> and <c>MINIMAX_MODEL</c> env-var names
    /// are NO LONGER injected into the subprocess. They remain available inside
    /// PDFTraductor.Api as a fallback for <see cref="ISensitiveValueProvider"/>
    /// only — they must not be re-emitted to pdf2zh. Doing so would leak the
    /// secret into another process variable name unnecessarily.
    ///
    /// The credentials NEVER appear in <see cref="ProcessStartInfo.ArgumentList"/>.
    /// </summary>
    /// <remarks>
    /// Exposed as <c>internal static</c> so unit tests can verify the propagation
    /// deterministically without spawning the real subprocess.
    /// </remarks>
    public static IEnumerable<KeyValuePair<string, string>> BuildSubprocessEnvironment(
        ISensitiveValueProvider secrets,
        MiniMaxOptions options,
        Func<string, string?> envReader)
    {
        var apiKey = secrets.GetMiniMaxApiKey();
        if (!string.IsNullOrEmpty(apiKey))
        {
            yield return new KeyValuePair<string, string>("OPENAILIKED_API_KEY", apiKey);
        }

        var model = secrets.GetMiniMaxModel();
        if (!string.IsNullOrWhiteSpace(model))
        {
            yield return new KeyValuePair<string, string>("OPENAILIKED_MODEL", model);
        }

        var baseUrl = options.BaseUrl;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            yield return new KeyValuePair<string, string>("OPENAILIKED_BASE_URL", baseUrl.TrimEnd('/'));
        }

        var keep = new[]
        {
            "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "TMP", "TEMP", "USERPROFILE", "HOME",
            "HF_ENDPOINT", "HF_HOME", "HUGGINGFACE_HUB_CACHE"
        };

        foreach (var key in keep)
        {
            string? v;
            try { v = envReader(key); }
            catch { v = null; }

            if (!string.IsNullOrEmpty(v))
            {
                yield return new KeyValuePair<string, string>(key, v);
            }
        }
    }

    public static SinglePdfTranslationOutcome BuildTimeoutOutcome(
        string detail,
        int? pagesCompleted,
        double? lastPercent,
        long peakRssBytes,
        TimeSpan totalCpu,
        int? exitCode)
    {
        return new SinglePdfTranslationOutcome(
            Success: false,
            ErrorDetail: detail,
            MonoOutputPath: null,
            PagesCompletedObserved: pagesCompleted,
            LastObservedPhaseProgress: lastPercent,
            OutputSizeBytes: null,
            PeakWorkingSetMb: peakRssBytes / (1024 * 1024),
            CpuTimeMs: (long)totalCpu.TotalMilliseconds,
            ExitCode: exitCode ?? -1);
    }

    public static string? FindMonoPdf(string directory, string inputBaseName)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var candidates = Directory.EnumerateFiles(directory, "*-mono.pdf", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(inputBaseName))
        {
            var preferred = candidates.FirstOrDefault(c =>
                string.Equals(StripMonoSuffix(Path.GetFileNameWithoutExtension(c)),
                    inputBaseName, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return candidates[0];
    }

    private static string StripMonoSuffix(string? fileNameWithoutExtension)
    {
        const string suffix = "-mono";
        if (string.IsNullOrEmpty(fileNameWithoutExtension)) return string.Empty;
        return fileNameWithoutExtension.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? fileNameWithoutExtension[..^suffix.Length]
            : fileNameWithoutExtension;
    }

    private string SafeArgsForLog(IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            var a = arguments[i];
            if (a.Contains(' ') || a.Contains('"'))
            {
                sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
            }
            else
            {
                sb.Append(a);
            }
        }

        return sb.ToString();
    }
}
