using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.PdfMerging;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class ChunkedPdfTranslationEngineTests : IDisposable
{
    private readonly string _root;
    private readonly string _inputDir;
    private readonly string _jobsDir;

    public ChunkedPdfTranslationEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_chunked_" + Guid.NewGuid().ToString("N"));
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

    private string CreatePdf(string name, int pages)
    {
        var path = Path.Combine(_inputDir, name);
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            doc.AddPage();
        }
        doc.Save(path);
        return path;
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

    private static int ParseChunkIndex(string inputPath)
    {
        var dirName = Path.GetFileName(Path.GetDirectoryName(inputPath)!);
        return int.Parse(dirName.Replace("chunk-", ""));
    }

    private ChunkedHarness NewHarness(
        FakeSinglePdfTranslationEngine? inner = null,
        IPdfMerger? merger = null,
        FakeJobStore? jobs = null,
        ITranslationChunkStore? chunks = null,
        IChunkRetryDelay? retryDelay = null,
        ITranslationResourceGovernor? governor = null,
        IChunkWorkerPool? workerPool = null,
        Action<PdfTranslationOptions>? configureOptions = null,
        Action<TechnicalContentPreservationOptions>? configurePreservation = null)
    {
        return new ChunkedHarness(
            _root,
            _jobsDir,
            inner ?? new FakeSinglePdfTranslationEngine(),
            merger ?? new FakePdfMerger(),
            jobs ?? new FakeJobStore(_jobsDir),
            chunks ?? new InMemoryTranslationChunkStore(
                id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
                (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}")),
            retryDelay ?? new ImmediateChunkRetryDelay(),
            governor ?? new TranslationResourceGovernor(1),
            workerPool ?? new ChunkWorkerPool(Microsoft.Extensions.Logging.Abstractions.NullLogger<ChunkWorkerPool>.Instance),
            configureOptions,
            configurePreservation);
    }

    [Fact]
    public async Task FastPath_ChunkingDisabled_DelegatesOnce_WithoutCreatingChunks()
    {
        var input = CreatePdf("a.pdf", 10);
        var merger = new FakePdfMerger();
        var inner = new FakeSinglePdfTranslationEngine();
        var harness = NewHarness(
            inner: inner,
            merger: merger,
            configureOptions: o => o.Chunking.Enabled = false);
        var job = harness.NewJob("a.pdf", input);

        var fields = harness.NewFields();
        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Single(inner.Calls);
        Assert.False(job.ChunkingApplied);
        Assert.Null(job.TotalChunks);
    }

    [Fact]
    public async Task FastPath_RequestedPagesBelowChunkSize_DelegatesOnce()
    {
        var input = CreatePdf("b.pdf", 100);
        var inner = new FakeSinglePdfTranslationEngine();
        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 50; });
        var job = harness.NewJob("b.pdf", input);
        var fields = harness.NewFields(pages: "1-3");

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Single(inner.Calls);
        Assert.False(job.ChunkingApplied);
    }

    [Fact]
    public async Task ChunkingEnabled_FullDocument_AlwaysCreatesChunks_EvenIfSingle()
    {
        var input = CreatePdf("c.pdf", 4);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 3; });
        var job = harness.NewJob("c.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success && job.ChunkingApplied, $"outcome.Success={outcome.Success} ChunkingApplied={job.ChunkingApplied} Completed={job.CompletedChunks} Failed={job.FailedChunks} MergedPath='{outcome.MonoOutputPath}'");
        Assert.True(job.ChunkingApplied);
        Assert.Equal(2, job.TotalChunks);
        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.Equal(2, chunks.Count);
    }

    [Fact]
    public async Task ChunkingEnabled_PassesPreparedInput_NoDashP_AndSlicesPages()
    {
        var input = CreatePdf("d.pdf", 10);
        var inner = new FakeSinglePdfTranslationEngine();
        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 5; });
        var job = harness.NewJob("d.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal(2, job.TotalChunks);
        Assert.All(inner.Calls, call =>
        {
            Assert.True(call.PreparedInput);
            Assert.Null(call.Pages);
        });
        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.All(chunks, c => Assert.NotNull(c.InputPath));
        Assert.All(chunks, c => Assert.True(File.Exists(c.InputPath!)));
        Assert.Equal(2, job.PhysicalSlicesCreated);
    }

    [Fact]
    public async Task ChunkProcessing_IsSequentialByChunkIndex()
    {
        var input = CreatePdf("e.pdf", 30);
        var order = new List<int>();
        var inner = new FakeSinglePdfTranslationEngine();
        inner.Resolver = (job, fields) =>
        {
            var chunk = ParseChunkIndex(fields.InputPath!);
            order.Add(chunk);
            var outputDir = fields.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var monoPath = Path.Combine(outputDir, $"output-{chunk}.pdf");
            CreatePdfAt(monoPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: monoPath,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: 1,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0);
        };
        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("e.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal(new[] { 1, 2, 3 }, order);
    }

    [Fact]
    public async Task TransientTimeout_RetriesThenSucceeds()
    {
        var input = CreatePdf("f.pdf", 30);
        var inner = new FakeSinglePdfTranslationEngine();
        var calls = 0;
        inner.WriteOutputFiles = true;
        inner.Resolver = (job, fields) =>
        {
            calls++;
            if (calls == 1)
            {
                return new SinglePdfTranslationOutcome(
                    Success: false,
                    ErrorDetail: "pdf2zh timed out after 120 minutes.",
                    MonoOutputPath: null,
                    PagesCompletedObserved: null,
                    LastObservedPhaseProgress: null,
                    OutputSizeBytes: null,
                    PeakWorkingSetMb: null,
                    CpuTimeMs: null,
                    ExitCode: null);
            }
            var outputDir = fields.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, "output.pdf");
            CreatePdfAt(outputPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: outputPath,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: 1,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0);
        };
        var retryDelay = new ImmediateChunkRetryDelay();
        var harness = NewHarness(
            inner: inner,
            retryDelay: retryDelay,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxChunkAttempts = 2; });
        var job = harness.NewJob("f.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal(4, calls);
        Assert.NotEmpty(retryDelay.Calls);
        Assert.Equal(1, job.RetriedChunks);
    }

    [Fact]
    public async Task FatalError_DoesNotRetry_AndStopsNextChunk()
    {
        var input = CreatePdf("g.pdf", 30);
        var inner = new FakeSinglePdfTranslationEngine();
        var calls = new List<int>();
        inner.Resolver = (job, fields) =>
        {
            var chunkIndex = ParseChunkIndex(fields.InputPath!);
            calls.Add(chunkIndex);
            return new SinglePdfTranslationOutcome(
                Success: false,
                ErrorDetail: "Translation prompt file not found at configured path 'tools/prompts/missing.txt'.",
                MonoOutputPath: null,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: null,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: null);
        };
        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxChunkAttempts = 5; });
        var job = harness.NewJob("g.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Single(calls);
        Assert.Equal(1, calls[0]);
        Assert.Equal(1, job.FailedChunks);
        Assert.Equal(0, job.CompletedChunks);
    }

    [Fact]
    public async Task CancelledChunk_ResetToPendingAndReprocessedOnResume()
    {
        var input = CreatePdf("h.pdf", 30);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("h.pdf", input);
        var fields = harness.NewFields();

        var chunkStore = harness.ChunkStore;
        var inner = (FakeSinglePdfTranslationEngine)harness.Inner;
        var calls = 0;
        inner.Resolver = (j, f) =>
        {
            calls++;
            var chunk = ParseChunkIndex(f.InputPath!);
            var outputDir = f.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var monoPath = Path.Combine(outputDir, $"output-{chunk}.pdf");
            CreatePdfAt(monoPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: monoPath,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: 1,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0);
        };

        var firstOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success);
        Assert.Equal(3, calls);

        var existingChunks = await chunkStore.ListAsync(job.Id, CancellationToken.None);
        var first = existingChunks[0];
        first.Status = TranslationChunkStatus.Cancelled;
        first.OutputPath = null;
        first.CompletedAt = null;
        await chunkStore.SaveAsync(job.Id, first, CancellationToken.None);

        var secondOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(secondOutcome.Success);
        Assert.Equal(4, calls);
        var chunksAfterResume = await chunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.Equal(TranslationChunkStatus.Completed, chunksAfterResume[0].Status);
    }

    [Fact]
    public async Task Resume_SkipsCompletedChunks_WhenOutputExists()
    {
        var input = CreatePdf("i.pdf", 30);
        var chunkStore = new InMemoryTranslationChunkStore(
            id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var harness = NewHarness(
            chunks: chunkStore,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("i.pdf", input);
        var fields = harness.NewFields();

        var firstOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success);
        Assert.True(firstOutcome.Success, "First run failed. ErrorDetail=" + (firstOutcome.ErrorDetail ?? "<null>") + " Completed=" + job.CompletedChunks + " Failed=" + job.FailedChunks);
        var chunksAfterFirst = await chunkStore.ListAsync(job.Id, CancellationToken.None);
        foreach (var c in chunksAfterFirst)
        {
            Assert.True(File.Exists(c.OutputPath!), $"Chunk {c.ChunkIndex} output should exist: {c.OutputPath}");
        }

        var secondHarness = NewHarness(
            chunks: chunkStore,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        secondHarness.Jobs.Jobs[job.Id] = job;
        var inner2 = (FakeSinglePdfTranslationEngine)secondHarness.Inner;
        inner2.WriteOutputFiles = false;
        var calls = 0;
        inner2.Resolver = (j, f) =>
        {
            calls++;
            return new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: null,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: null,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0);
        };

        var outcome = await secondHarness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success, $"Second run failed: {outcome.ErrorDetail}. MergedPath={outcome.MonoOutputPath ?? "<null>"}");
        Assert.Equal(0, calls);
        Assert.Equal(3, job.CompletedChunks);
    }

    [Fact]
    public async Task Resume_StaleProcessingChunk_ResetsToPending_AndRetried()
    {
        var input = CreatePdf("j.pdf", 10);
        var chunkStore = new InMemoryTranslationChunkStore(
            id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var harness = NewHarness(
            chunks: chunkStore,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 3; });
        var job = harness.NewJob("j.pdf", input);

        var chunkDir = Path.Combine(_jobsDir, job.Id.ToString("N"), "work", "chunks", "chunk-0001");
        Directory.CreateDirectory(chunkDir);
        var inputPath = Path.Combine(chunkDir, "input.pdf");
        CreatePdfAt(inputPath, 10);
        var existing = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 3,
            Status = TranslationChunkStatus.Processing,
            InputPath = inputPath,
            AttemptCount = 1,
            StartedAt = DateTime.UtcNow.AddMinutes(-30)
        };
        await chunkStore.SaveAsync(job.Id, existing, CancellationToken.None);

        var fields = harness.NewFields();
        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        var chunks = await chunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.True(outcome.Success, $"outcome={outcome.Success} err={outcome.ErrorDetail}");
        Assert.Equal(4, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(TranslationChunkStatus.Completed, c.Status));
    }

    [Fact]
    public async Task Resume_InvalidCompletedOutput_Reprocesses()
    {
        var input = CreatePdf("k.pdf", 10);
        var chunkStore = new InMemoryTranslationChunkStore(
            id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var harness = NewHarness(
            chunks: chunkStore,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 3; });
        var job = harness.NewJob("k.pdf", input);

        var chunkDir = Path.Combine(_jobsDir, job.Id.ToString("N"), "work", "chunks", "chunk-0001");
        Directory.CreateDirectory(chunkDir);
        var inputPath = Path.Combine(chunkDir, "input.pdf");
        CreatePdfAt(inputPath, 3);
        var fakeOutput = Path.Combine(chunkDir, "output.pdf");
        File.WriteAllText(fakeOutput, "not a pdf");
        var existing = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 1,
            OriginalEndPage = 3,
            Status = TranslationChunkStatus.Completed,
            InputPath = inputPath,
            OutputPath = fakeOutput,
            AttemptCount = 1,
            StartedAt = DateTime.UtcNow.AddMinutes(-30),
            CompletedAt = DateTime.UtcNow.AddMinutes(-29)
        };
        await chunkStore.SaveAsync(job.Id, existing, CancellationToken.None);

        var fields = harness.NewFields();
        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        var chunks = await chunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.Equal(4, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(TranslationChunkStatus.Completed, c.Status));
        Assert.NotEqual(fakeOutput, chunks[0].OutputPath);
    }

    [Fact]
    public async Task AllComplete_MergesOnce_NoInnerCall_WhenMergedExists()
    {
        var input = CreatePdf("l.pdf", 30);
        var merger = new FakePdfMerger();
        var inner = new FakeSinglePdfTranslationEngine();
        var harness = NewHarness(
            inner: inner,
            merger: merger,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("l.pdf", input);
        var fields = harness.NewFields();

        var firstOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success);
        Assert.NotNull(firstOutcome.MonoOutputPath);
        Assert.True(File.Exists(firstOutcome.MonoOutputPath!));
        var mergerCalls = merger.LastSources.Count;

        var innerCalls = inner.Calls.Count;
        var secondOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(secondOutcome.Success);
        Assert.Equal(innerCalls, inner.Calls.Count);
        Assert.Equal(mergerCalls, merger.LastSources.Count);
        Assert.Equal(firstOutcome.MonoOutputPath, secondOutcome.MonoOutputPath);
    }

    [Fact]
    public async Task AllComplete_MissingMergedOutput_MergesOnly_NoInnerCall()
    {
        var input = CreatePdf("m.pdf", 30);
        var merger = new FakePdfMerger();
        var inner = new FakeSinglePdfTranslationEngine();
        var harness = NewHarness(
            inner: inner,
            merger: merger,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("m.pdf", input);
        var fields = harness.NewFields();

        var firstOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success);
        var initialInnerCalls = inner.Calls.Count;
        var initialMergeCount = merger.LastSources.Count;
        File.Delete(firstOutcome.MonoOutputPath!);

        var secondOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(secondOutcome.Success);
        Assert.Equal(initialInnerCalls, inner.Calls.Count);
        Assert.Equal(initialMergeCount, merger.LastSources.Count);
    }

    [Fact]
    public async Task MergeFailure_PreservesChunks_AndResumesWithMergeOnly()
    {
        var input = CreatePdf("n.pdf", 30);
        var merger = new FakePdfMerger { ThrowOnMerge = new PdfMergeException("merge_failed", "boom") };
        var inner = new FakeSinglePdfTranslationEngine();
        var harness = NewHarness(
            inner: inner,
            merger: merger,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("n.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.False(outcome.Success);
        var innerCallsBeforeRetry = inner.Calls.Count;
        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.NotNull(c.OutputPath));
        Assert.All(chunks, c => Assert.True(File.Exists(c.OutputPath!)));

        merger.ThrowOnMerge = null;
        var retry = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(retry.Success);
        Assert.Equal(innerCallsBeforeRetry, inner.Calls.Count);
    }

    [Fact]
    public async Task Checkpoints_Persist_AcrossInvocations()
    {
        var input = CreatePdf("o.pdf", 30);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxChunkAttempts = 1; });
        var job = harness.NewJob("o.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(outcome.Success);

        Assert.NotNull(job.ConfigSnapshot);
        Assert.Equal(3, job.TotalChunks);
        Assert.Equal(3, job.CompletedChunks);
        Assert.True(job.OverallProgressPercent >= 99.9);
        Assert.True(job.MergeElapsedMs > 0);
        Assert.True(job.SliceElapsedMs > 0);
        Assert.True(job.ActiveProcessingElapsedMs >= 0);
        Assert.NotNull(job.Progress);
        Assert.Equal(3, job.Progress!.Total);
        Assert.Equal(3, job.Progress.Completed);
    }

    [Fact]
    public async Task ResourceGovernor_Acquired_OncePerChunk()
    {
        var input = CreatePdf("p.pdf", 30);
        var governor = new CountingResourceGovernor(1);
        var harness = NewHarness(
            governor: governor,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("p.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal(3, governor.AcquireCount);
    }

    [Fact]
    public async Task Resume_IncompatibleSnapshot_AbortsWithoutWork()
    {
        var input = CreatePdf("q.pdf", 10);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("q.pdf", input);
        var fields = harness.NewFields();

        await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        var secondHarness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 7; });
        secondHarness.Jobs.Jobs[job.Id] = job;
        var outcome = await secondHarness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("incompatible", outcome.ErrorDetail!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Merge_OrderedByChunkIndex_NotStorageOrder()
    {
        var input = CreatePdf("r.pdf", 30);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("r.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(outcome.Success);

        Assert.NotNull(harness.Merger.LastSources);
        Assert.Equal(3, harness.Merger.LastSources.Count);
        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var expectedOrder = chunks.OrderBy(c => c.ChunkIndex).Select(c => c.OutputPath!).ToList();
        Assert.Equal(expectedOrder, harness.Merger.LastSources!);
    }

    [Fact]
    public async Task CancelMidRun_LeavesChunk1Completed_Chunk2Cancelled_Chunk3Pending()
    {
        var input = CreatePdf("s.pdf", 30);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("s.pdf", input);
        var fields = harness.NewFields();

        var inner = (FakeSinglePdfTranslationEngine)harness.Inner;
        using var cts = new CancellationTokenSource();
        var processedChunks = new List<int>();
        var invocationCount = 0;
        inner.Resolver = (j, f) =>
        {
            var currentInvocation = ++invocationCount;
            var chunk = ParseChunkIndex(f.InputPath!);
            processedChunks.Add(chunk);
            if (chunk == 2 && currentInvocation == 2)
            {
                cts.Cancel();
                throw new OperationCanceledException();
            }
            var outputDir = f.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var monoPath = Path.Combine(outputDir, $"output-{chunk}.pdf");
            CreatePdfAt(monoPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: monoPath,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: 1,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0);
        };

        var firstOutcome = await harness.Engine.RunAsync(job, fields, cts.Token);
        Assert.False(firstOutcome.Success);
        Assert.Equal(new[] { 1, 2 }, processedChunks);

        var chunksAfterCancel = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.Equal(3, chunksAfterCancel.Count);
        Assert.Equal(TranslationChunkStatus.Completed, chunksAfterCancel[0].Status);
        Assert.Equal(TranslationChunkStatus.Cancelled, chunksAfterCancel[1].Status);
        Assert.Equal(TranslationChunkStatus.Pending, chunksAfterCancel[2].Status);

        processedChunks.Clear();
        invocationCount = 0;

        var secondOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(secondOutcome.Success);
        Assert.Contains(2, processedChunks);
        Assert.Contains(3, processedChunks);

        var chunksAfterResume = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.All(chunksAfterResume, c => Assert.Equal(TranslationChunkStatus.Completed, c.Status));
        Assert.NotNull(secondOutcome.MonoOutputPath);
        Assert.True(File.Exists(secondOutcome.MonoOutputPath!));
    }

    [Fact]
    public async Task AttemptCount_PersistsAcrossInvocations()
    {
        var input = CreatePdf("t.pdf", 30);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxChunkAttempts = 3; });
        var job = harness.NewJob("t.pdf", input);
        var fields = harness.NewFields();

        var inner = (FakeSinglePdfTranslationEngine)harness.Inner;
        var attemptCounter = new Dictionary<int, int>();
        inner.Resolver = (j, f) =>
        {
            var chunk = ParseChunkIndex(f.InputPath!);
            attemptCounter.TryGetValue(chunk, out var currentAttempt);
            currentAttempt++;
            attemptCounter[chunk] = currentAttempt;
            if (chunk == 1 && currentAttempt == 1)
            {
                return new SinglePdfTranslationOutcome(
                    Success: false,
                    ErrorDetail: "pdf2zh timed out after 120 minutes.",
                    MonoOutputPath: null,
                    PagesCompletedObserved: null,
                    LastObservedPhaseProgress: null,
                    OutputSizeBytes: null,
                    PeakWorkingSetMb: null,
                    CpuTimeMs: null,
                    ExitCode: null);
            }
            var outputDir = f.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var monoPath = Path.Combine(outputDir, $"output-{chunk}.pdf");
            CreatePdfAt(monoPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: monoPath,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: 1,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0);
        };

        var firstOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success);

        var chunksAfterFirst = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var chunk1 = chunksAfterFirst.First(c => c.ChunkIndex == 1);
        Assert.Equal(2, chunk1.AttemptCount);
        Assert.Equal(2, attemptCounter[1]);

        var secondOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(secondOutcome.Success);

        Assert.Equal(2, attemptCounter[1]);
        var chunksAfterSecond = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        chunk1 = chunksAfterSecond.First(c => c.ChunkIndex == 1);
        Assert.Equal(2, chunk1.AttemptCount);
    }

    [Fact]
    public async Task Resume_DoesNotRequireInput_WhenOutputIsValid()
    {
        var input = CreatePdf("u.pdf", 30);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("u.pdf", input);
        var fields = harness.NewFields();

        var firstOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success);

        var chunksAfterFirst = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        foreach (var c in chunksAfterFirst)
        {
            if (!string.IsNullOrEmpty(c.InputPath) && File.Exists(c.InputPath))
            {
                File.Delete(c.InputPath);
            }
        }

        var secondOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(secondOutcome.Success);
        Assert.NotNull(secondOutcome.MonoOutputPath);
        Assert.True(File.Exists(secondOutcome.MonoOutputPath!));
    }

    [Fact]
    public async Task SliceError_IsFatal_DoesNotStartNextChunk()
    {
        var input = CreatePdf("v.pdf", 30);
        var harness = NewHarness(
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        harness.SetExtractorBehavior(throwOnExtract: true);
        var job = harness.NewJob("v.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Contains("Slice extraction failed", outcome.ErrorDetail!);
        Assert.Equal(1, job.FailedChunks);
        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.Equal(3, chunks.Count);
        Assert.Equal(TranslationChunkStatus.Failed, chunks[0].Status);
        Assert.NotEqual(TranslationChunkStatus.Failed, chunks[1].Status);
        Assert.NotEqual(TranslationChunkStatus.Failed, chunks[2].Status);
        Assert.Null(chunks[0].InputPath);
    }

    [Fact]
    public async Task RecomputeAggregates_FromStaleCounters_SkipsCompletedAndProcessesOthers()
    {
        var input = CreatePdf("w.pdf", 40);
        var chunkStore = new InMemoryTranslationChunkStore(
            id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var harness = NewHarness(
            chunks: chunkStore,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; });
        var job = harness.NewJob("w.pdf", input);

        for (var idx = 1; idx <= 2; idx++)
        {
            var dir = Path.Combine(_jobsDir, job.Id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}");
            Directory.CreateDirectory(dir);
            var inputPath = Path.Combine(dir, "input.pdf");
            CreatePdfAt(inputPath, 10);
            var outputDir = Path.Combine(dir, "output");
            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, "output.pdf");
            CreatePdfAt(outputPath, 10);
            var c = new TranslationChunk
            {
                Id = $"chunk-{idx:D4}",
                ChunkIndex = idx,
                OriginalStartPage = 1 + (idx - 1) * 10,
                OriginalEndPage = idx * 10,
                Status = TranslationChunkStatus.Completed,
                InputPath = inputPath,
                OutputPath = outputPath,
                AttemptCount = 1,
                StartedAt = DateTime.UtcNow.AddMinutes(-10),
                CompletedAt = DateTime.UtcNow.AddMinutes(-9)
            };
            await chunkStore.SaveAsync(job.Id, c, CancellationToken.None);
        }

        var stale = new TranslationChunk
        {
            Id = "chunk-0003",
            ChunkIndex = 3,
            OriginalStartPage = 21,
            OriginalEndPage = 30,
            Status = TranslationChunkStatus.Processing,
            InputPath = null,
            AttemptCount = 1,
            StartedAt = DateTime.UtcNow.AddMinutes(-30)
        };
        await chunkStore.SaveAsync(job.Id, stale, CancellationToken.None);

        var pending = new TranslationChunk
        {
            Id = "chunk-0004",
            ChunkIndex = 4,
            OriginalStartPage = 31,
            OriginalEndPage = 40,
            Status = TranslationChunkStatus.Pending,
            InputPath = null,
            AttemptCount = 0
        };
        await chunkStore.SaveAsync(job.Id, pending, CancellationToken.None);

        job.CompletedChunks = 0;
        job.FailedChunks = 0;
        job.CancelledChunks = 0;
        job.CompletedPages = 0;
        job.RetriedChunks = 99;

        var fields = harness.NewFields();
        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal(4, job.CompletedChunks);
        Assert.Equal(40, job.CompletedPages);
        Assert.NotNull(outcome.MonoOutputPath);
        Assert.True(File.Exists(outcome.MonoOutputPath!));
        var chunks = await chunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.All(chunks, c => Assert.Equal(TranslationChunkStatus.Completed, c.Status));
    }

    private sealed class CountingResourceGovernor : ITranslationResourceGovernor
    {
        private readonly ITranslationResourceGovernor _inner;
        public int AcquireCount { get; private set; }

        public CountingResourceGovernor(int capacity)
        {
            _inner = new TranslationResourceGovernor(capacity);
        }

        public int Capacity => _inner.Capacity;
        public int Available => _inner.Available;
        public int InFlight => _inner.InFlight;

        public ITranslationResourceLease Acquire(CancellationToken cancellationToken)
        {
            AcquireCount++;
            return _inner.Acquire(cancellationToken);
        }

        public ValueTask<ITranslationResourceLease> AcquireAsync(CancellationToken cancellationToken)
        {
            AcquireCount++;
            return _inner.AcquireAsync(cancellationToken);
        }

        public bool TryAcquire(out ITranslationResourceLease? lease)
        {
            if (_inner.TryAcquire(out lease))
            {
                AcquireCount++;
                return true;
            }
            return false;
        }
    }

    private sealed class ChunkedHarness
    {
        private readonly PdfTranslationOptions _options;
        private readonly TechnicalContentPreservationOptions _preservation;
        private readonly FakeJobStore _jobStore;
        private readonly SwitchableExtractor _extractor;

        public ChunkedHarness(
            string root,
            string jobsDir,
            FakeSinglePdfTranslationEngine inner,
            IPdfMerger merger,
            FakeJobStore jobs,
            ITranslationChunkStore chunks,
            IChunkRetryDelay retryDelay,
            ITranslationResourceGovernor governor,
            IChunkWorkerPool workerPool,
            Action<PdfTranslationOptions>? configureOptions,
            Action<TechnicalContentPreservationOptions>? configurePreservation)
        {
            _jobStore = jobs;
            var promptFile = Path.Combine(root, "prompt-stub.txt");
            File.WriteAllText(promptFile, "stub prompt for tests");
            _options = new PdfTranslationOptions
            {
                PromptPath = promptFile,
                Chunking = new ChunkingOptions()
            };
            configureOptions?.Invoke(_options);
            _preservation = new TechnicalContentPreservationOptions();
            configurePreservation?.Invoke(_preservation);

            var jobsGuard = new JobsPathGuard(jobsDir);
            var secretProvider = new FakeSensitiveValueProvider("test-key-not-real");
            var promptResolver = new PromptPathResolver();
            var promptComposer = new PromptComposer();
            var env = new StubHostEnvironment(root);
            Inner = inner;
            Merger = (FakePdfMerger)merger;
            ChunkStore = chunks;
            Jobs = jobs;
            _extractor = new SwitchableExtractor();
            EngineLog = new List<string>();
            var engineLogger = new ListLoggerFactory(EngineLog).CreateLogger<ChunkedPdfTranslationEngine>();
            Engine = new ChunkedPdfTranslationEngine(
                inner,
                chunks,
                jobs,
                _extractor,
                merger,
                governor,
                retryDelay,
                Microsoft.Extensions.Options.Options.Create(_options),
                Microsoft.Extensions.Options.Options.Create(new MiniMaxOptions()),
                Microsoft.Extensions.Options.Options.Create(_preservation),
                promptResolver,
                promptComposer,
                secretProvider,
                jobsGuard,
                env,
                engineLogger,
                workerPool);
        }

        public ISinglePdfTranslationEngine Inner { get; }
        public FakePdfMerger Merger { get; }
        public ITranslationChunkStore ChunkStore { get; }
        public FakeJobStore Jobs { get; }
        public ChunkedPdfTranslationEngine Engine { get; }
        public List<string> EngineLog { get; }
        public PdfTranslationOptions Options => _options;

        public void SetExtractorBehavior(bool throwOnExtract)
        {
            _extractor.ThrowOnExtract = throwOnExtract;
        }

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
            _jobStore.Jobs[job.Id] = job;
            return job;
        }

        public TranslationRequestFields NewFields(string? pages = null)
        {
            return new TranslationRequestFields
            {
                SourceLanguage = "en",
                TargetLanguage = "es",
                Pages = pages,
                Threads = _options.Threads,
                Service = _options.TranslationService,
                PromptPath = _options.PromptPath,
                Preservation = _preservation,
                SkipSubsetFonts = _options.SkipSubsetFonts
            };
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

    private sealed class ListLoggerFactory : ILoggerFactory
    {
        private readonly List<string> _sink;

        public ListLoggerFactory(List<string> sink)
        {
            _sink = sink;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new ListLogger(_sink);
        }

        public void Dispose()
        {
        }

        private sealed class ListLogger : ILogger
        {
            private readonly List<string> _sink;

            public ListLogger(List<string> sink)
            {
                _sink = sink;
            }

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => new NoopScope();
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                _sink.Add($"{logLevel}: {formatter(state, exception)}");
            }

            private sealed class NoopScope : IDisposable
            {
                public void Dispose()
                {
                }
            }
        }
    }

    private sealed class SwitchableExtractor : IPdfPageExtractor
    {
        private readonly FakePdfPageExtractor _inner = new();

        public bool ThrowOnExtract { get; set; }

        public int Extract(string sourcePath, IReadOnlyList<int> pages, string outputPath)
        {
            if (ThrowOnExtract)
            {
                throw new InvalidOperationException("Simulated slice failure.");
            }
            return _inner.Extract(sourcePath, pages, outputPath);
        }
    }
}
