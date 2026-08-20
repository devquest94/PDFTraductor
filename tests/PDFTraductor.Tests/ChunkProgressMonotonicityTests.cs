using System.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Performance;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.PdfMerging;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Progress;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class ChunkProgressMonotonicityTests : IDisposable
{
    private readonly string _root;
    private readonly string _inputDir;
    private readonly string _jobsDir;

    public ChunkProgressMonotonicityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_phaseA_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _inputDir = Path.Combine(_root, "input");
        _jobsDir = Path.Combine(_root, "jobs");
        Directory.CreateDirectory(_inputDir);
        Directory.CreateDirectory(_jobsDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static void CreatePdfAt(string path, int pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            doc.AddPage();
        }
        doc.Save(path);
    }

    private string CreatePdf(string name, int pages)
    {
        var path = Path.Combine(_inputDir, name);
        CreatePdfAt(path, pages);
        return path;
    }

    [Fact]
    public void Progress_NeverRegressesWithinChunk()
    {
        var state = PdfMathTranslateEngine.CreateProgressState();

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "100%|████████████|50/100 (50%)", null);
        Assert.Equal(50, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "100%|████████████|30/100 (30%)", null);
        Assert.Equal(50, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "100%|████████████|70/100 (70%)", null);
        Assert.Equal(70, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "100%|████████████|0/100 (0%)", null);
        Assert.Equal(70, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "noise 5/9 ignored", null);
        Assert.Equal(70, state.PagesCompleted);
    }

    [Fact]
    public void Progress_NeverRegressesAcrossProviderError()
    {
        var state = PdfMathTranslateEngine.CreateProgressState();
        PdfMathTranslateEngine.UpdateProgressForTesting(state, "100%|████████████|50/100 (50%)", null);
        Assert.Equal(50, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "ERROR/HTTP 529 from provider, retrying", null);
        Assert.Equal(50, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "Traceback (most recent call last):", null);
        Assert.Equal(50, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "ValueError: 529 internal state corrupted", null);
        Assert.Equal(50, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "  0%|          | 0/50 (0%)", null);
        Assert.Equal(50, state.PagesCompleted);

        PdfMathTranslateEngine.UpdateProgressForTesting(state, "100%|████████████|55/100 (55%)", null);
        Assert.Equal(55, state.PagesCompleted);
    }

    [Fact]
    public async Task OverallProgress_NeverRegresses()
    {
        var chunkStore = new InMemoryTranslationChunkStore();
        var harness = CreateAggregateHarness(chunkStore);

        var job = harness.NewJob(500);
        var c1 = CreateChunk(1, TranslationChunkStatus.Completed, pageCount: 100, observed: null, elapsedMs: 1000);
        var c2 = CreateChunk(2, TranslationChunkStatus.Completed, pageCount: 100, observed: null, elapsedMs: 1000);
        var c3 = CreateChunk(3, TranslationChunkStatus.Completed, pageCount: 100, observed: null, elapsedMs: 1000);
        var c4 = CreateChunk(4, TranslationChunkStatus.Completed, pageCount: 100, observed: null, elapsedMs: 1000);
        var c5 = CreateChunk(5, TranslationChunkStatus.Processing, pageCount: 100, observed: 34, elapsedMs: 500);
        await chunkStore.SaveAsync(job.Id, c1, default);
        await chunkStore.SaveAsync(job.Id, c2, default);
        await chunkStore.SaveAsync(job.Id, c3, default);
        await chunkStore.SaveAsync(job.Id, c4, default);
        await chunkStore.SaveAsync(job.Id, c5, default);

        harness.InvokeRecompute(job);
        Assert.Equal(434, job.CompletedPages);

        c5.PagesCompletedObserved = 8;
        await chunkStore.SaveAsync(job.Id, c5, default);
        harness.InvokeRecompute(job);
        Assert.Equal(434, job.CompletedPages);

        c5.PagesCompletedObserved = 40;
        await chunkStore.SaveAsync(job.Id, c5, default);
        harness.InvokeRecompute(job);
        Assert.Equal(440, job.CompletedPages);
        Assert.True(job.MaxObservedCompletedPages >= 440);
    }

    [Fact]
    public async Task ParallelProgress_SumsActiveChunksWithoutDoubleCounting()
    {
        var chunkStore = new InMemoryTranslationChunkStore();
        var harness = CreateAggregateHarness(chunkStore);
        var job = harness.NewJob(150);

        var c1 = CreateChunk(1, TranslationChunkStatus.Completed, pageCount: 50, observed: null, elapsedMs: 1000);
        var c2 = CreateChunk(2, TranslationChunkStatus.Completed, pageCount: 50, observed: null, elapsedMs: 1000);
        var c3 = CreateChunk(3, TranslationChunkStatus.Processing, pageCount: 50, observed: 25, elapsedMs: 500);
        await chunkStore.SaveAsync(job.Id, c1, default);
        await chunkStore.SaveAsync(job.Id, c2, default);
        await chunkStore.SaveAsync(job.Id, c3, default);

        harness.InvokeRecompute(job);

        Assert.Equal(125, job.CompletedPages);
        Assert.Equal(83.33, job.OverallProgressPercent);
    }

    [Fact]
    public async Task CompletedJob_ReportsExactly100Percent()
    {
        var chunkStore = new InMemoryTranslationChunkStore();
        var harness = CreateAggregateHarness(chunkStore);
        var job = harness.NewJob(30);

        for (var i = 1; i <= 3; i++)
        {
            var chunk = CreateChunk(i, TranslationChunkStatus.Completed, pageCount: 10, observed: 10, elapsedMs: 500);
            await chunkStore.SaveAsync(job.Id, chunk, default);
        }
        harness.InvokeRecompute(job);

        Assert.Equal(30, job.CompletedPages);
        Assert.Equal(100.0, job.OverallProgressPercent);
    }

    [Fact]
    public async Task SuccessfulChunk_RequestedPagesEqualsChunkPageCount()
    {
        var harness = CreateEngineHarness(inner: new SuccessInner());
        var input = CreatePdf("success.pdf", 12);
        var job = harness.NewJob("success.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(outcome.Success, $"Engine failed: {outcome.ErrorDetail}");

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, c =>
        {
            Assert.NotNull(c.PagesCompletedObserved);
            Assert.Equal(c.PageCount, c.PagesCompletedObserved!.Value);
        });
    }

    [Fact]
    public async Task SuccessfulChunk_CompletedPagesEqualsChunkPageCount()
    {
        var harness = CreateEngineHarness(inner: new SuccessInner());
        var input = CreatePdf("completed.pdf", 12);
        var job = harness.NewJob("completed.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(outcome.Success, $"Engine failed: {outcome.ErrorDetail}");

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.NotEmpty(chunks);
        foreach (var c in chunks)
        {
            Assert.NotNull(c.PagesCompletedObserved);
            Assert.Equal(c.PageCount, c.PagesCompletedObserved!.Value);
        }
    }

    [Fact]
    public async Task SuccessfulChunk_HasTranslationElapsed()
    {
        var harness = CreateEngineHarness(inner: new SuccessInner());
        var input = CreatePdf("elapsed.pdf", 12);
        var job = harness.NewJob("elapsed.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(outcome.Success, $"Engine failed: {outcome.ErrorDetail}");

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.NotEmpty(chunks);
        foreach (var c in chunks)
        {
            Assert.True(c.ElapsedMs > 0, $"Chunk {c.ChunkIndex} should have positive ElapsedMs");
        }
    }

    [Fact]
    public async Task SuccessfulChunk_HasPagesPerMinute()
    {
        var harness = CreateEngineHarness(inner: new SuccessInner());
        var input = CreatePdf("ppm.pdf", 12);
        var job = harness.NewJob("ppm.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(outcome.Success, $"Engine failed: {outcome.ErrorDetail}");

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.NotEmpty(chunks);
        foreach (var c in chunks)
        {
            Assert.NotNull(c.PagesPerMinute);
            Assert.True(c.PagesPerMinute!.Value > 0, $"Chunk {c.ChunkIndex} PagesPerMinute should be positive");
        }
    }

    [Fact]
    public async Task FailedChunk_UsesObservedPagesForThroughput()
    {
        var input = CreatePdf("fail.pdf", 54);
        var harness = CreateEngineHarness(
            inner: new FailingInner(observedCompletedPages: 27),
            chunkSize: 27);
        var job = harness.NewJob("fail.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.False(outcome.Success);

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.NotEmpty(chunks);
        var c = chunks[0];
        Assert.NotNull(c.PagesCompletedObserved);
        Assert.NotNull(c.PagesPerMinute);
        var minutes = c.ElapsedMs / 60000.0;
        var expected = c.PagesCompletedObserved!.Value / minutes;
        Assert.Equal(expected, c.PagesPerMinute!.Value, 4);
        Assert.Equal(27, c.PagesCompletedObserved!.Value);
    }

    [Fact]
    public void EffectivePagesPerMinute_IsWallClock()
    {
        var job = new JobRecord
        {
            Id = Guid.NewGuid(),
            RequestedPages = 100,
            StartedAt = DateTime.UtcNow.AddMinutes(-2),
            CompletedPages = 100
        };
        ChunkedPdfTranslationEngine.ComputeEffectivePagesPerMinuteForTesting(job);

        Assert.NotNull(job.EffectivePagesPerMinute);
        Assert.True(job.EffectivePagesPerMinute!.Value > 0);
        Assert.True(job.EffectivePagesPerMinute.Value < 100);
    }

    [Fact]
    public void MaxObservedConcurrentChunks_TracksPeaks()
    {
        var metrics = new JobAggregateMetrics();
        Assert.Equal(0, metrics.MaxObservedConcurrentChunks);

        var s1 = metrics.TrackChunk();
        Assert.Equal(1, metrics.MaxObservedConcurrentChunks);

        var s2 = metrics.TrackChunk();
        Assert.Equal(2, metrics.MaxObservedConcurrentChunks);

        s2.Dispose();
        s1.Dispose();
        Assert.Equal(2, metrics.MaxObservedConcurrentChunks);
        Assert.Equal(0, metrics.ActiveChunks);

        var job = new JobRecord();
        metrics.SyncToRecord(job);
        Assert.Equal(2, job.MaxObservedConcurrentChunks);
    }

    [Fact]
    public void MaxObservedPdf2ZhProcesses_TracksPeaks()
    {
        var metrics = new JobAggregateMetrics();
        var s1 = metrics.TrackPdf2ZhProcess();
        var s2 = metrics.TrackPdf2ZhProcess();
        var s3 = metrics.TrackPdf2ZhProcess();
        Assert.Equal(3, metrics.MaxObservedPdf2ZhProcesses);

        s3.Dispose();
        s2.Dispose();
        Assert.Equal(3, metrics.MaxObservedPdf2ZhProcesses);
        Assert.Equal(1, metrics.ActivePdf2ZhProcesses);

        s1.Dispose();

        var job = new JobRecord();
        metrics.SyncToRecord(job);
        Assert.Equal(3, job.MaxObservedPdf2ZhProcesses);
    }

    [Fact]
    public async Task ProviderCleanup_ReleasesSemaphorePermits_AfterCancellation()
    {
        using var governor = new TranslationResourceGovernor(1);

        Assert.Equal(1, governor.Available);

        var cts = new CancellationTokenSource();

        var trackTask = Task.Run(async () =>
        {
            await using var lease = await governor.AcquireAsync(cts.Token);
            Assert.Equal(0, governor.Available);
            Assert.Equal(1, governor.InFlight);
            await Task.Delay(50, cts.Token);
        });

        await Task.Delay(10);
        cts.Cancel();

        try { await trackTask; } catch (OperationCanceledException) { }

        var spinDeadline = DateTime.UtcNow.AddSeconds(3);
        while (governor.Available < 1 && DateTime.UtcNow < spinDeadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(1, governor.Available);
        Assert.Equal(0, governor.InFlight);
    }

    [Fact]
    public void ChunkProgressTracker_TracksMaxCurrentAndPercent()
    {
        var t = new ChunkProgressTracker();
        var obs = t.Observe(new Pdf2ZhProgressSample(10.0, 5, 50), 50);
        Assert.True(obs.CurrentUpdated);
        Assert.True(obs.PercentUpdated);
        Assert.Equal(5, t.MaxObservedCurrent);
        Assert.Equal(50, t.MaxObservedTotal);
        Assert.Equal(10.0, t.MaxObservedPercent);

        obs = t.Observe(new Pdf2ZhProgressSample(5.0, 3, 30), 50);
        Assert.False(obs.CurrentUpdated);
        Assert.False(obs.PercentUpdated);
        Assert.False(obs.TotalUpdated);
        Assert.Equal(5, t.MaxObservedCurrent);
        Assert.Equal(50, t.MaxObservedTotal);

        obs = t.Observe(new Pdf2ZhProgressSample(20.0, 12, 50), 50);
        Assert.True(obs.CurrentUpdated);
        Assert.True(obs.PercentUpdated);
        Assert.Equal(12, t.MaxObservedCurrent);
        Assert.Equal(50, t.MaxObservedTotal);
        Assert.Equal(20.0, t.MaxObservedPercent);

        obs = t.Observe(new Pdf2ZhProgressSample(60.0, 100, 60), 50);
        Assert.True(obs.CurrentUpdated);
        Assert.Equal(50, t.MaxObservedCurrent);
        Assert.Equal(50, t.MaxObservedTotal);
    }

    [Fact]
    public async Task ProgressReporter_NeverRegressesChunkPagesCompletedObserved()
    {
        var chunkStore = new InMemoryTranslationChunkStore();
        var jobStore = new FakeJobStore();
        var job = new JobRecord
        {
            Id = Guid.NewGuid(),
            TotalChunks = 1,
            RequestedPages = 50,
            CurrentChunk = 1
        };
        var chunk = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 50,
            Status = TranslationChunkStatus.Processing
        };
        await chunkStore.SaveAsync(job.Id, chunk, default);
        jobStore.Jobs[job.Id] = job;

        var reporter = ChunkedPdfTranslationEngine.BuildChunkProgressReporter(
            job, chunk, chunkStore, jobStore, NullLogger.Instance);

        reporter(new Pdf2ZhProgressSample(60.0, 30, 50));
        Assert.Equal(30, chunk.PagesCompletedObserved);

        reporter(new Pdf2ZhProgressSample(20.0, 10, 50));
        Assert.Equal(30, chunk.PagesCompletedObserved);

        reporter(new Pdf2ZhProgressSample(80.0, 40, 50));
        Assert.Equal(40, chunk.PagesCompletedObserved);
    }

    [Fact]
    public async Task ProgressReporter_ChunkMonotonicityRespectedAcrossConcurrentCallbacks()
    {
        var chunkStore = new InMemoryTranslationChunkStore();
        var jobStore = new FakeJobStore();
        var job = new JobRecord
        {
            Id = Guid.NewGuid(),
            TotalChunks = 1,
            RequestedPages = 200,
            CurrentChunk = 1
        };
        var chunk = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 200,
            Status = TranslationChunkStatus.Processing
        };
        await chunkStore.SaveAsync(job.Id, chunk, default);
        jobStore.Jobs[job.Id] = job;

        var reporter = ChunkedPdfTranslationEngine.BuildChunkProgressReporter(
            job, chunk, chunkStore, jobStore, NullLogger.Instance);

        Parallel.For(0, 200, i =>
        {
            var observed = i + 1;
            reporter(new Pdf2ZhProgressSample(observed, observed, 200));
        });

        Assert.NotNull(chunk.PagesCompletedObserved);
        Assert.Equal(200, chunk.PagesCompletedObserved!.Value);
    }

    private static TranslationChunk CreateChunk(int index, TranslationChunkStatus status, int pageCount, int? observed, long elapsedMs)
    {
        return new TranslationChunk
        {
            Id = $"chunk-{index:D4}",
            ChunkIndex = index,
            OriginalStartPage = (index - 1) * pageCount + 1,
            OriginalEndPage = index * pageCount,
            Status = status,
            AttemptCount = 1,
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
            CompletedAt = status == TranslationChunkStatus.Completed ? DateTime.UtcNow.AddMinutes(-4) : null,
            ElapsedMs = elapsedMs,
            PagesCompletedObserved = observed,
            LastObservedPhaseProgress = observed.HasValue ? observed.Value * 2.0 : null
        };
    }

    private AggregateHarness CreateAggregateHarness(InMemoryTranslationChunkStore chunkStore)
    {
        var jobStore = new FakeJobStore(_jobsDir);
        var inner = new FakeSinglePdfTranslationEngine();
        var merger = new FakePdfMerger();
        var extractor = new FakePdfPageExtractor();
        var governor = new TranslationResourceGovernor(1);
        var pdfOptions = new PdfTranslationOptions
        {
            PromptPath = Path.Combine(_root, "prompt-" + Guid.NewGuid().ToString("N") + ".txt")
        };
        File.WriteAllText(pdfOptions.PromptPath, "stub");
        var jobsGuard = new JobsPathGuard(_jobsDir);
        var secretProvider = new FakeSensitiveValueProvider("k");
        var promptResolver = new PromptPathResolver();
        var promptComposer = new PromptComposer();
        var env = new StubHostEnvironment(_root);
        var engine = new ChunkedPdfTranslationEngine(
            inner,
            chunkStore,
            jobStore,
            extractor,
            merger,
            governor,
            new ImmediateChunkRetryDelay(),
            Microsoft.Extensions.Options.Options.Create(pdfOptions),
            Microsoft.Extensions.Options.Options.Create(new MiniMaxOptions()),
            Microsoft.Extensions.Options.Options.Create(new TechnicalContentPreservationOptions()),
            promptResolver,
            promptComposer,
            secretProvider,
            jobsGuard,
            env,
            NullLogger<ChunkedPdfTranslationEngine>.Instance,
            new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance));
        return new AggregateHarness(engine, jobStore);
    }

    private EngineHarness CreateEngineHarness(ISinglePdfTranslationEngine? inner = null, int chunkSize = 5)
    {
        var chunkStore = new InMemoryTranslationChunkStore(
            id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var jobStore = new FakeJobStore(_jobsDir);
        var innerEngine = inner ?? new FakeSinglePdfTranslationEngine();
        var merger = new FakePdfMerger();
        var extractor = new FakePdfPageExtractor();
        var governor = new TranslationResourceGovernor(1);
        var pdfOptions = new PdfTranslationOptions
        {
            PromptPath = Path.Combine(_root, "prompt-" + Guid.NewGuid().ToString("N") + ".txt"),
            Chunking = new ChunkingOptions()
        };
        File.WriteAllText(pdfOptions.PromptPath, "stub");
        pdfOptions.Chunking.ChunkSizePages = chunkSize;
        pdfOptions.Chunking.MaxChunkAttempts = 1;
        var jobsGuard = new JobsPathGuard(_jobsDir);
        var secretProvider = new FakeSensitiveValueProvider("k");
        var promptResolver = new PromptPathResolver();
        var promptComposer = new PromptComposer();
        var env = new StubHostEnvironment(_root);
        var engine = new ChunkedPdfTranslationEngine(
            innerEngine,
            chunkStore,
            jobStore,
            extractor,
            merger,
            governor,
            new ImmediateChunkRetryDelay(),
            Microsoft.Extensions.Options.Options.Create(pdfOptions),
            Microsoft.Extensions.Options.Options.Create(new MiniMaxOptions()),
            Microsoft.Extensions.Options.Options.Create(new TechnicalContentPreservationOptions()),
            promptResolver,
            promptComposer,
            secretProvider,
            jobsGuard,
            env,
            NullLogger<ChunkedPdfTranslationEngine>.Instance,
            new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance));
        return new EngineHarness(engine, jobStore, chunkStore);
    }

    private sealed class AggregateHarness
    {
        private readonly ChunkedPdfTranslationEngine _engine;
        public AggregateHarness(ChunkedPdfTranslationEngine engine, FakeJobStore jobs)
        {
            _engine = engine;
            Jobs = jobs;
        }

        public FakeJobStore Jobs { get; }

        public JobRecord NewJob(int requestedPages)
        {
            var job = new JobRecord
            {
                Id = Guid.NewGuid(),
                RequestedPages = requestedPages,
                TotalChunks = 5
            };
            Jobs.Jobs[job.Id] = job;
            return job;
        }

        public void InvokeRecompute(JobRecord job)
        {
            _engine.RecomputeAggregates(job);
        }
    }

    private sealed class EngineHarness
    {
        public EngineHarness(ChunkedPdfTranslationEngine engine, FakeJobStore jobs, ITranslationChunkStore chunks)
        {
            Engine = engine;
            Jobs = jobs;
            ChunkStore = chunks;
        }

        public ChunkedPdfTranslationEngine Engine { get; }
        public FakeJobStore Jobs { get; }
        public ITranslationChunkStore ChunkStore { get; }

        public JobRecord NewJob(string fileName, string inputPath)
        {
            var job = new JobRecord
            {
                Id = Guid.NewGuid(),
                OriginalFileName = fileName,
                SourceLanguage = "en",
                TargetLanguage = "es",
                Pages = null,
                InputFilePath = inputPath,
                Status = JobStatus.Processing,
                StartedAt = DateTime.UtcNow
            };
            Jobs.Jobs[job.Id] = job;
            return job;
        }

        public TranslationRequestFields NewFields()
        {
            return new TranslationRequestFields
            {
                SourceLanguage = "en",
                TargetLanguage = "es"
            };
        }
    }

    private sealed class FailingInner : ISinglePdfTranslationEngine
    {
        private readonly int? _observedCompletedPages;
        public FailingInner(int? observedCompletedPages)
        {
            _observedCompletedPages = observedCompletedPages;
        }

        public Task<SinglePdfTranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
        {
            return Task.FromResult(new SinglePdfTranslationOutcome(
                Success: false,
                ErrorDetail: "Translation prompt file not found at configured path 'tools/prompts/missing.txt'.",
                MonoOutputPath: null,
                PagesCompletedObserved: _observedCompletedPages,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: null,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: null));
        }
    }

    private sealed class SuccessInner : ISinglePdfTranslationEngine
    {
        public Task<SinglePdfTranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
        {
            int pages = 0;
            try
            {
                using var doc = PdfSharp.Pdf.IO.PdfReader.Open(fields.InputPath!, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                pages = doc.PageCount;
            }
            catch
            {
                pages = 0;
            }
            var outputDir = fields.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, "output.pdf");
            CreatePdfAt(outputPath, Math.Max(1, pages));
            return Task.FromResult(new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: outputPath,
                PagesCompletedObserved: pages,
                LastObservedPhaseProgress: 100.0,
                OutputSizeBytes: 1,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0));
        }
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public StubHostEnvironment(string root)
        {
            ContentRootPath = root;
        }

        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider
        {
            get => new NullFileProvider();
            set { }
        }
    }
}