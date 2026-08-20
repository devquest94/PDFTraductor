using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Performance;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.Progress;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class PhaseEProgressMetricsTests
{
    [Fact]
    public void Engine_TryExtractPercent_DelegatesToParser()
    {
        Assert.Equal(70.0, PdfMathTranslateEngine.TryExtractPercent("100%|████████████|7/10 (70%)"));
        Assert.Null(PdfMathTranslateEngine.TryExtractPercent("no numbers here"));
        Assert.Null(PdfMathTranslateEngine.TryExtractPercent("150%"));
        Assert.Equal(33.5, PdfMathTranslateEngine.TryExtractPercent("33.5%"));
    }

[Fact]
    public async Task ProgressReporter_UpdatesChunkAndJob_AndPersistsOnEmit()
    {
        var job = new JobRecord
        {
            Id = Guid.NewGuid(),
            TotalChunks = 2,
            RequestedPages = 127,
            CurrentChunk = 2
        };
        var chunk1 = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 50,
            Status = TranslationChunkStatus.Completed
        };
        var chunk2 = new TranslationChunk
        {
            Id = "chunk-0002",
            ChunkIndex = 2,
            OriginalStartPage = 51,
            OriginalEndPage = 127,
            Status = TranslationChunkStatus.Processing
        };

        var chunkStore = new InMemoryTranslationChunkStore();
        await chunkStore.SaveAsync(job.Id, chunk1, default);
        await chunkStore.SaveAsync(job.Id, chunk2, default);
        var jobStore = new FakeJobStore();
        jobStore.Jobs[job.Id] = job;

        var reporter = ChunkedPdfTranslationEngine.BuildChunkProgressReporter(
            job, chunk2, chunkStore, jobStore, NullLogger.Instance);

        reporter(new Pdf2ZhProgressSample(20.0, 25, 77));

        Assert.Equal(25, chunk2.PagesCompletedObserved);
        Assert.Equal(20.0, chunk2.LastObservedPhaseProgress);
        Assert.Equal(75, job.CompletedPages);
        Assert.Equal(59.06, job.OverallProgressPercent);

        var persistedJob = jobStore.Jobs[job.Id];
        Assert.Equal(75, persistedJob.CompletedPages);
        Assert.Equal(59.06, persistedJob.OverallProgressPercent);
        var persistedChunk = (await chunkStore.ListAsync(job.Id, default))
            .Single(c => c.ChunkIndex == 2);
        Assert.Equal(25, persistedChunk.PagesCompletedObserved);
    }

    [Fact]
    public async Task ProgressReporter_Throttles_SmallPercentChanges_AreCoalesced()
    {
        var job = new JobRecord { Id = Guid.NewGuid(), TotalChunks = 1, RequestedPages = 100, CurrentChunk = 1 };
        var chunk = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 100,
            Status = TranslationChunkStatus.Processing
        };
        var chunkStore = new InMemoryTranslationChunkStore();
        await chunkStore.SaveAsync(job.Id, chunk, default);
        var jobStore = new FakeJobStore();
        jobStore.Jobs[job.Id] = job;

        var reporter = ChunkedPdfTranslationEngine.BuildChunkProgressReporter(
            job, chunk, chunkStore, jobStore, NullLogger.Instance);

        reporter(new Pdf2ZhProgressSample(10.0, 10, 100));
        Assert.Equal(10, job.CompletedPages);

        reporter(new Pdf2ZhProgressSample(12.0, 12, 100));
        Assert.Equal(10, job.CompletedPages);

        reporter(new Pdf2ZhProgressSample(16.0, 16, 100));
        Assert.Equal(16, job.CompletedPages);
    }

    [Fact]
    public async Task ProgressReporter_RecomputedAcrossChunks_50Plus25_Of127_Is59_06()
    {
        var job = new JobRecord { Id = Guid.NewGuid(), TotalChunks = 2, RequestedPages = 127, CurrentChunk = 2 };
        var completed = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 50,
            Status = TranslationChunkStatus.Completed
        };
        var processing = new TranslationChunk
        {
            Id = "chunk-0002",
            ChunkIndex = 2,
            OriginalStartPage = 51,
            OriginalEndPage = 127,
            Status = TranslationChunkStatus.Processing
        };
        var chunkStore = new InMemoryTranslationChunkStore();
        await chunkStore.SaveAsync(job.Id, completed, default);
        await chunkStore.SaveAsync(job.Id, processing, default);
        var jobStore = new FakeJobStore();
        jobStore.Jobs[job.Id] = job;

        var reporter = ChunkedPdfTranslationEngine.BuildChunkProgressReporter(
            job, processing, chunkStore, jobStore, NullLogger.Instance);

        reporter(new Pdf2ZhProgressSample(19.7, 25, 77));

        Assert.Equal(75, job.CompletedPages);
        Assert.Equal(59.06, job.OverallProgressPercent);
    }

    [Fact]
    public async Task ProgressReporter_ClampsObservedToChunkPageCount()
    {
        var job = new JobRecord { Id = Guid.NewGuid(), TotalChunks = 1, RequestedPages = 10, CurrentChunk = 1 };
        var chunk = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 10,
            Status = TranslationChunkStatus.Processing
        };
        var chunkStore = new InMemoryTranslationChunkStore();
        await chunkStore.SaveAsync(job.Id, chunk, default);
        var jobStore = new FakeJobStore();
        jobStore.Jobs[job.Id] = job;

        var reporter = ChunkedPdfTranslationEngine.BuildChunkProgressReporter(
            job, chunk, chunkStore, jobStore, NullLogger.Instance);

        reporter(new Pdf2ZhProgressSample(150.0, 999, 10));

        Assert.Equal(10, job.CompletedPages);
        Assert.Equal(100.0, job.OverallProgressPercent);
    }

    [Fact]
    public void ProgressReporter_ReporterThrowing_DoesNotPropagate()
    {
        var job = new JobRecord { Id = Guid.NewGuid(), RequestedPages = 5 };
        var chunk = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 5,
            Status = TranslationChunkStatus.Processing
        };
        var chunkStore = new ThrowingChunkStore();
        var jobStore = new FakeJobStore();
        jobStore.Jobs[job.Id] = job;
        var reporter = ChunkedPdfTranslationEngine.BuildChunkProgressReporter(
            job, chunk, chunkStore, jobStore, NullLogger.Instance);

        var ex = Record.Exception(() =>
            reporter(new Pdf2ZhProgressSample(10.0, 1, 5)));
        Assert.Null(ex);
        Assert.Equal(1, chunk.PagesCompletedObserved);
    }

    [Fact]
    public async Task Heartbeat_LogsChunkContextFields_WhenProvided()
    {
        var provider = new TestSinkLoggerProvider();
        var logger = provider.CreateLogger("heartbeat");
        var sw = Stopwatch.StartNew();
        var metrics = new FakeProcessMetrics
        {
            HasExited = false,
            Pid = 42,
            WorkingSet64 = 512L * 1024 * 1024,
            PeakWorkingSet64 = 600L * 1024 * 1024
        };
        var observed = 0;
        var ctx = new PdfMathTranslateEngine.HeartbeatContext(
            new ChunkProgressContext(ChunkIndex: 2, TotalChunks: 5, RequestedPages: 251, CompletedPagesAccessor: () => observed),
            () => observed);

        using var cts = new CancellationTokenSource();
        var task = PdfMathTranslateEngine.RunHeartbeatLoopAsync(
            metrics, sw, new CpuTracker(), Guid.NewGuid(), logger,
            TimeSpan.FromMilliseconds(20), cts.Token, ctx);
        observed = 30;
        await Task.Delay(200);
        cts.Cancel();
        await task;

        var heartbeat = provider.Sink.FirstOrDefault(l => l.Contains("[heartbeat]"));
        Assert.NotNull(heartbeat);
        Assert.Contains("ChunkIndex=2", heartbeat!);
        Assert.Contains("TotalChunks=5", heartbeat!);
        Assert.Contains("CompletedPages=30", heartbeat!);
        Assert.Contains("RequestedPages=251", heartbeat!);
        Assert.Contains("OverallProgress=", heartbeat!);
        Assert.Contains("PID=42", heartbeat!);
    }

    [Fact]
    public void BuildTimeoutOutcome_NeverReturnsNullMetrics()
    {
        var outcome = PdfMathTranslateEngine.BuildTimeoutOutcome(
            "pdf2zh timed out after 120 minutes.",
            pagesCompleted: 45,
            lastPercent: 35.0,
            peakRssBytes: 1024L * 1024 * 1024,
            totalCpu: TimeSpan.FromSeconds(12),
            exitCode: null);

        Assert.False(outcome.Success);
        Assert.Equal(45, outcome.PagesCompletedObserved);
        Assert.Equal(35.0, outcome.LastObservedPhaseProgress);
        Assert.NotNull(outcome.PeakWorkingSetMb);
        Assert.NotNull(outcome.CpuTimeMs);
        Assert.NotNull(outcome.ExitCode);
        Assert.Equal(-1, outcome.ExitCode);
        Assert.Null(outcome.MonoOutputPath);
        Assert.Null(outcome.OutputSizeBytes);
    }

    [Fact]
    public void ThroughputCalculator_Failure_251PagesOver120Minutes_Is2_0917()
    {
        var sut = ThroughputCalculator.Instance;
        var elapsed = TimeSpan.FromMinutes(120);
        var result = sut.Failure(observedCompletedPages: 251, activeElapsed: elapsed);
        Assert.NotNull(result);
        Assert.Equal(2.0917, result!.Value, 4);
    }

    [Fact]
    public void ThroughputCalculator_Success_827PagesOver1Minute_Is827()
    {
        var sut = ThroughputCalculator.Instance;
        var elapsed = TimeSpan.FromMinutes(1);
        var result = sut.Success(requestedPages: 827, activeElapsed: elapsed);
        Assert.NotNull(result);
        Assert.Equal(827.0, result!.Value, 4);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(null, 100)]
    public void ThroughputCalculator_Success_NullWhenInputsInvalid(int? requestedPages, int elapsedSeconds)
    {
        var sut = ThroughputCalculator.Instance;
        var result = sut.Success(requestedPages, TimeSpan.FromSeconds(elapsedSeconds));
        Assert.Null(result);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(null, 100)]
    public void ThroughputCalculator_Failure_NullWhenNoObserved(int? observed, int elapsedSeconds)
    {
        var sut = ThroughputCalculator.Instance;
        var result = sut.Failure(observed, TimeSpan.FromSeconds(elapsedSeconds));
        Assert.Null(result);
    }

    [Fact]
    public void PreparedChunkInput_RecordsPhysicalSlicingApplied_True_WithChunkPageCount()
    {
        var sink = new ConcurrentQueue<string>();
        var logger = new EPerfTestSinkProvider(sink).CreateLogger<TranslationPerformanceRecorder>("perf");
        var recorder = new TranslationPerformanceRecorder(
            jobId: Guid.NewGuid(),
            inputPages: 100,
            requestedPages: 100,
            physicalSlicingEnabled: true,
            threads: 4,
            skipSubsetFonts: false,
            logger: logger);
        recorder.RecordPhysicalSlicing(enabled: true);
        recorder.RecordPhysicalSlicingApplied(applied: true, physicalInputPages: 50);
        recorder.RecordActiveProcessing(TimeSpan.FromMinutes(2));
        recorder.RecordProgress(50, 50, 100);

        using (recorder) { }

        var report = recorder.BuildReport();
        Assert.True(report.PhysicalSlicingEnabled);
        Assert.True(report.PhysicalSlicingApplied);
        Assert.Equal(50, report.PhysicalInputPages);
        var line = sink.Single();
        Assert.Contains("PhysicalSlicingApplied=True", line);
        Assert.Contains("PhysicalInputPages=50", line);
    }

    [Fact]
    public void FullDocumentFastPath_RecordsPhysicalSlicingApplied_False()
    {
        var sink = new ConcurrentQueue<string>();
        var logger = new EPerfTestSinkProvider(sink).CreateLogger<TranslationPerformanceRecorder>("perf");
        var recorder = new TranslationPerformanceRecorder(
            jobId: Guid.NewGuid(),
            inputPages: 200,
            requestedPages: 200,
            physicalSlicingEnabled: true,
            threads: 4,
            skipSubsetFonts: false,
            logger: logger);
        recorder.RecordPhysicalSlicing(enabled: true);
        recorder.RecordPhysicalSlicingApplied(applied: false, physicalInputPages: 200);
        recorder.RecordActiveProcessing(TimeSpan.FromMinutes(5));
        recorder.RecordProgress(200, 200, 100);

        using (recorder) { }

        var report = recorder.BuildReport();
        Assert.True(report.PhysicalSlicingEnabled);
        Assert.False(report.PhysicalSlicingApplied);
        Assert.Equal(200, report.PhysicalInputPages);
    }

    [Fact]
    public void PagesPerMinute_LoggedAsNa_NotZero_WhenUncomputable()
    {
        var sink = new ConcurrentQueue<string>();
        var logger = new EPerfTestSinkProvider(sink).CreateLogger<TranslationPerformanceRecorder>("perf");
        var recorder = new TranslationPerformanceRecorder(
            jobId: Guid.NewGuid(),
            inputPages: 0,
            requestedPages: 0,
            physicalSlicingEnabled: false,
            threads: 4,
            skipSubsetFonts: false,
            logger: logger);
        recorder.RecordPhysicalSlicing(enabled: false);
        recorder.RecordPhysicalSlicingApplied(applied: false, physicalInputPages: 0);

        using (recorder) { }

        var line = sink.Single();
        Assert.Contains("PagesPerMinute=n/a", line);
        Assert.DoesNotContain("PagesPerMinute=0.00", line);
    }

[Fact]
    public async Task JobRecord_Aggregates_TranslationElapsedMs_AndAveragePagesPerMinute()
    {
        var harness = new ChunkedAggregateHarness();
        var job = harness.NewJob();
        await harness.PersistCompletedChunksAsync(job, new[]
        {
            (PageCount: 100, ElapsedMs: 60_000L),
            (PageCount: 80, ElapsedMs: 45_000L),
            (PageCount: 50, ElapsedMs: 30_000L)
        });
        job.ActiveProcessingElapsedMs = 180_000;

        harness.InvokeRecompute(job);

        Assert.Equal(230, job.CompletedPages);
        Assert.Equal(135_000L, job.TranslationElapsedMs);
        Assert.NotNull(job.AveragePagesPerMinute);
        Assert.Equal(Math.Round(230.0 / 3.0, 4), job.AveragePagesPerMinute);
    }

    [Fact]
    public async Task JobRecord_AveragePagesPerMinute_IsNull_WhenActiveElapsedZero()
    {
        var harness = new ChunkedAggregateHarness();
        var job = harness.NewJob();
        await harness.PersistCompletedChunksAsync(job, new[] { (PageCount: 50, ElapsedMs: 10_000L) });
        job.ActiveProcessingElapsedMs = 0;

        harness.InvokeRecompute(job);

        Assert.Null(job.AveragePagesPerMinute);
    }

    private sealed class ChunkedAggregateHarness
    {
        public Guid JobId { get; } = Guid.NewGuid();
        public InMemoryTranslationChunkStore ChunkStore { get; } = new();
        public FakeJobStore JobStore { get; } = new();
        public FakeSinglePdfTranslationEngine Inner { get; } = new();
        public FakePdfMerger Merger { get; } = new();
        public FakePdfPageExtractor Extractor { get; } = new();
        public ITranslationResourceGovernor Governor { get; } = new TranslationResourceGovernor(1);
        public ChunkedPdfTranslationEngine Engine { get; }

        public ChunkedAggregateHarness()
        {
            var pdfOptions = new PDFTraductor.Api.Configuration.PdfTranslationOptions
            {
                PromptPath = Path.Combine(Path.GetTempPath(), "phasee_prompt_" + Guid.NewGuid().ToString("N") + ".txt")
            };
            File.WriteAllText(pdfOptions.PromptPath, "stub");
            Engine = new ChunkedPdfTranslationEngine(
                Inner,
                ChunkStore,
                JobStore,
                Extractor,
                Merger,
                Governor,
                new ImmediateChunkRetryDelay(),
                Microsoft.Extensions.Options.Options.Create(pdfOptions),
                Microsoft.Extensions.Options.Options.Create(new PDFTraductor.Api.Configuration.MiniMaxOptions()),
                Microsoft.Extensions.Options.Options.Create(new PDFTraductor.Api.Configuration.TechnicalContentPreservationOptions()),
                new PromptPathResolver(),
                new PromptComposer(),
                new FakeSensitiveValueProvider("k"),
                new JobsPathGuard(Path.Combine(Path.GetTempPath(), "phaseE_" + Guid.NewGuid().ToString("N"))),
                new AggregateHostEnv(),
                NullLogger<ChunkedPdfTranslationEngine>.Instance,
                new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance));
        }

        public JobRecord NewJob()
        {
            return new JobRecord
            {
                Id = JobId,
                RequestedPages = 230,
                TotalChunks = 3
            };
        }

        public async Task<List<TranslationChunk>> PersistCompletedChunksAsync(JobRecord job, (int PageCount, long ElapsedMs)[] specs)
        {
            JobStore.Jobs[job.Id] = job;
            var idx = 1;
            foreach (var (pages, elapsed) in specs)
            {
                var chunk = new TranslationChunk
                {
                    Id = $"chunk-{idx:D4}",
                    ChunkIndex = idx,
                    OriginalStartPage = 1,
                    OriginalEndPage = pages,
                    Status = TranslationChunkStatus.Completed,
                    ElapsedMs = elapsed,
                    AttemptCount = 1,
                    StartedAt = DateTime.UtcNow.AddMinutes(-10),
                    CompletedAt = DateTime.UtcNow.AddMinutes(-9)
                };
                await ChunkStore.SaveAsync(job.Id, chunk, default);
                idx++;
            }
            return (await ChunkStore.ListAsync(job.Id, default)).ToList();
        }

        public void InvokeRecompute(JobRecord job)
        {
            typeof(ChunkedPdfTranslationEngine)
                .GetMethod("RecomputeAggregatesFromStore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(Engine, new object[] { job });
        }
    }

    private sealed class AggregateHostEnv : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public AggregateHostEnv() { ContentRootPath = Path.GetTempPath(); }
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "T";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider
        {
            get => new Microsoft.Extensions.FileProviders.NullFileProvider();
            set { }
        }
    }

    private sealed class ThrowingChunkStore : ITranslationChunkStore
    {
        public string GetChunksRoot(Guid jobId) => string.Empty;
        public string GetChunkDirectory(Guid jobId, int chunkIndex) => string.Empty;
        public Task<TranslationChunk?> GetAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken)
            => throw new InvalidOperationException("store unavailable");
        public Task SaveAsync(Guid jobId, TranslationChunk chunk, CancellationToken cancellationToken)
            => throw new InvalidOperationException("store unavailable");
        public Task<IReadOnlyList<TranslationChunk>> ListAsync(Guid jobId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("store unavailable");
        public Task DeleteAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken)
            => throw new InvalidOperationException("store unavailable");
    }

    private sealed class EPerfTestSinkProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _sink;
        public EPerfTestSinkProvider(ConcurrentQueue<string> sink) { _sink = sink; }
        public ILogger CreateLogger(string categoryName) => new EPerfSink(_sink);
        public ILogger<T> CreateLogger<T>(string categoryName) => new EPerfSinkTyped<T>(_sink);
        public void Dispose() { }
    }

    private sealed class EPerfSink : ILogger
    {
        private readonly ConcurrentQueue<string> _sink;
        public EPerfSink(ConcurrentQueue<string> sink) { _sink = sink; }
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => new Ns();
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter) => _sink.Enqueue(formatter(state, ex));
        private sealed class Ns : IDisposable { public void Dispose() { } }
    }

    private sealed class EPerfSinkTyped<T> : ILogger<T>
    {
        private readonly EPerfSink _inner;
        public EPerfSinkTyped(ConcurrentQueue<string> sink) { _inner = new EPerfSink(sink); }
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter) => _inner.Log(level, id, state, ex, formatter);
    }
}
