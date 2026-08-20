using System.Collections.Concurrent;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.PdfMerging;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class PhaseCChunkParallelismTests : IDisposable
{
    private readonly string _root;
    private readonly string _jobsDir;

    public PhaseCChunkParallelismTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_phasec_" + Guid.NewGuid().ToString("N"));
        _jobsDir = Path.Combine(_root, "jobs");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_jobsDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string CreatePdf(string name, int pages)
    {
        var path = Path.Combine(_root, name);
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

    private static SinglePdfTranslationOutcome SuccessOutcome(TranslationRequestFields fields)
    {
        var outputDir = fields.OutputDirectory!;
        Directory.CreateDirectory(outputDir);
        var monoPath = Path.Combine(outputDir, "output.pdf");
        var pages = 1;
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(fields.InputPath!, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            pages = doc.PageCount;
        }
        catch { }
        CreatePdfAt(monoPath, pages);
        return new SinglePdfTranslationOutcome(
            Success: true,
            ErrorDetail: null,
            MonoOutputPath: monoPath,
            PagesCompletedObserved: null,
            LastObservedPhaseProgress: null,
            OutputSizeBytes: new FileInfo(monoPath).Length,
            PeakWorkingSetMb: null,
            CpuTimeMs: null,
            ExitCode: 0);
    }

    private Harness NewHarness(
        FakeSinglePdfTranslationEngine? inner = null,
        FakeJobStore? jobs = null,
        ITranslationChunkStore? chunks = null,
        IChunkWorkerPool? pool = null,
        ITranslationResourceGovernor? governor = null,
        IChunkRetryDelay? retryDelay = null,
        Action<PdfTranslationOptions>? configureOptions = null)
    {
        return new Harness(
            _root,
            _jobsDir,
            inner ?? new FakeSinglePdfTranslationEngine(),
            jobs ?? new FakeJobStore(_jobsDir),
            chunks ?? new InMemoryTranslationChunkStore(
                id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
                (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}")),
            pool ?? new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance),
            governor ?? new PeakGovernor(4),
            retryDelay ?? new ImmediateChunkRetryDelay(),
            configureOptions);
    }

    [Fact]
    public async Task ParallelChunks_CompleteOutOfOrder_MergeInOriginalOrder()
    {
        var input = CreatePdf("outoforder.pdf", 30);
        var harness = NewHarness(
            inner: new FakeSinglePdfTranslationEngine(),
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 3; });

        var inner = (FakeSinglePdfTranslationEngine)harness.Inner;
        inner.AsyncResolver = async (j, f, ct) =>
        {
            var chunk = ParseChunkIndex(f.InputPath!);
            var orderedDelay = chunk switch
            {
                1 => 300,
                2 => 30,
                3 => 150,
                _ => 0
            };
            await Task.Delay(orderedDelay, ct);
            return SuccessOutcome(f);
        };

        var job = harness.NewJob("outoforder.pdf", input);
        var fields = harness.NewFields();
        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success, $"outcome={outcome.Success} err={outcome.ErrorDetail}");
        Assert.Equal(3, job.CompletedChunks);
        Assert.NotNull(harness.Merger.LastSources);
        Assert.Equal(3, harness.Merger.LastSources!.Count);
        var orderedExpected = new[] { 1, 2, 3 };
        var chunkIdRegex = new System.Text.RegularExpressions.Regex(@"chunk-(\d{4})");
        for (var i = 0; i < orderedExpected.Length; i++)
        {
            var src = harness.Merger.LastSources[i];
            var match = chunkIdRegex.Match(src);
            Assert.True(match.Success, $"Merged source '{src}' did not contain a chunk-XX marker.");
            var idx = int.Parse(match.Groups[1].Value);
            Assert.Equal(orderedExpected[i], idx);
        }
    }

    [Fact]
    public async Task ParallelChunks_NeverExceedsMaxParallel()
    {
        var peak = 0;
        var current = 0;
        var gate = new object();

        var chunks = new List<TranslationChunk>();
        for (var i = 1; i <= 4; i++)
        {
            chunks.Add(new TranslationChunk
            {
                Id = $"chunk-{i:D4}",
                ChunkIndex = i,
                OriginalStartPage = 1,
                OriginalEndPage = 10,
                Status = TranslationChunkStatus.Pending
            });
        }

        Func<TranslationChunk, CancellationToken, Task<ChunkExecutionResult>> executor = async (chunk, ct) =>
        {
            lock (gate)
            {
                current++;
                if (current > peak) peak = current;
            }
            try
            {
                await Task.Delay(200, ct);
            }
            finally
            {
                lock (gate) { current--; }
            }
            return new ChunkExecutionResult(ChunkExecutionOutcome.Completed, "ok-" + chunk.ChunkIndex, null);
        };

        var pool = new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance);
        var executed = await pool.RunAsync(chunks, executor, 2, CancellationToken.None);

        Assert.Equal(4, executed);
        Assert.True(peak <= 2, $"peak={peak}");
        Assert.True(peak >= 1, "at least one chunk should have been observed in flight");
    }

    [Fact]
    public async Task ParallelResume_SkipsCompletedChunks()
    {
        var input = CreatePdf("skip.pdf", 30);
        var sharedChunks = new InMemoryTranslationChunkStore(
            id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));

        var harness1 = NewHarness(
            chunks: sharedChunks,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 3; });
        var job = harness1.NewJob("skip.pdf", input);
        var fields = harness1.NewFields();

        var firstOutcome = await harness1.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success, $"first={firstOutcome.Success} err={firstOutcome.ErrorDetail}");
        Assert.Equal(3, job.CompletedChunks);

        var harness2 = NewHarness(
            chunks: sharedChunks,
            inner: new FakeSinglePdfTranslationEngine(),
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 3; });
        harness2.Jobs.Jobs[job.Id] = job;

        var secondInner = (FakeSinglePdfTranslationEngine)harness2.Inner;
        secondInner.AsyncResolver = (_, _, _) =>
            throw new InvalidOperationException("Inner engine should not be called for skipped chunks.");

        var resume = await harness2.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(resume.Success, $"resume={resume.Success} err={resume.ErrorDetail}");
        Assert.Empty(secondInner.Calls);
    }

    [Fact]
    public async Task ParallelResume_DoesNotDuplicateActiveChunk()
    {
        var input = CreatePdf("dup.pdf", 30);
        var inner = new FakeSinglePdfTranslationEngine();
        var invocations = new ConcurrentDictionary<int, int>();
        inner.AsyncResolver = async (j, f, ct) =>
        {
            var chunk = ParseChunkIndex(f.InputPath!);
            invocations.AddOrUpdate(chunk, 1, (_, v) => v + 1);
            await Task.Delay(40, ct);
            return SuccessOutcome(f);
        };

        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 3; });
        var job = harness.NewJob("dup.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(outcome.Success, $"outcome={outcome.Success} err={outcome.ErrorDetail}");
        Assert.Equal(3, invocations.Count);
        Assert.All(invocations, kv => Assert.Equal(1, kv.Value));
    }

    [Fact]
    public async Task ParallelResume_ResumesMultiplePendingWithinLimit()
    {
        var input = CreatePdf("pending.pdf", 30);
        var inner = new FakeSinglePdfTranslationEngine();
        var current = 0;
        var peak = 0;
        var gate = new object();
        inner.AsyncResolver = async (j, f, ct) =>
        {
            lock (gate)
            {
                current++;
                if (current > peak) peak = current;
            }
            try
            {
                await Task.Delay(80, ct);
            }
            finally
            {
                lock (gate) { current--; }
            }
            return SuccessOutcome(f);
        };
        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 2; });
        var job = harness.NewJob("pending.pdf", input);
        var fields = harness.NewFields();
        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success, $"outcome={outcome.Success} err={outcome.ErrorDetail}");
        Assert.Equal(3, job.CompletedChunks);
        Assert.True(peak <= 2, $"peak={peak}");
        Assert.True(job.MaxObservedConcurrentChunks <= 2, $"job.MaxObservedConcurrentChunks={job.MaxObservedConcurrentChunks}");
    }

    [Fact]
    public async Task Cancel_CancelsAllActiveChunks()
    {
        var input = CreatePdf("cancel.pdf", 30);
        var inner = new FakeSinglePdfTranslationEngine();
        var activeChunks = new ConcurrentDictionary<int, bool>();
        var canReturn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        inner.AsyncResolver = async (j, f, ct) =>
        {
            var chunk = ParseChunkIndex(f.InputPath!);
            activeChunks[chunk] = true;
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return SuccessOutcome(f);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
        };

        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 3; });
        var job = harness.NewJob("cancel.pdf", input);
        var fields = harness.NewFields();

        using var cts = new CancellationTokenSource();
        var runTask = harness.Engine.RunAsync(job, fields, cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (activeChunks.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.True(activeChunks.Count >= 2, $"activeChunks.Count={activeChunks.Count}");

        cts.Cancel();
        var outcome = await runTask;

        Assert.False(outcome.Success);
        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.All(chunks.Where(c => activeChunks.ContainsKey(c.ChunkIndex)), c =>
            Assert.Equal(TranslationChunkStatus.Cancelled, c.Status));
    }

    [Fact]
    public async Task Cancel_DoesNotStartNewChunks()
    {
        var input = CreatePdf("nonew.pdf", 40);
        var inner = new FakeSinglePdfTranslationEngine();
        var started = new ConcurrentDictionary<int, bool>();
        var startedGate = new CountdownEvent(2);

        inner.AsyncResolver = async (j, f, ct) =>
        {
            var chunk = ParseChunkIndex(f.InputPath!);
            started[chunk] = true;
            startedGate.Signal();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return SuccessOutcome(f);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
        };

        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 2; });
        var job = harness.NewJob("nonew.pdf", input);
        var fields = harness.NewFields();

        using var cts = new CancellationTokenSource();
        var runTask = harness.Engine.RunAsync(job, fields, cts.Token);

        Assert.True(startedGate.Wait(TimeSpan.FromSeconds(3)));
        await Task.Delay(50);
        cts.Cancel();
        var outcome = await runTask;

        Assert.False(outcome.Success);
        Assert.Equal(2, started.Count);

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.Equal(4, chunks.Count);
        var pending = chunks.Count(c => c.Status == TranslationChunkStatus.Pending);
        Assert.Equal(2, pending);
        var chunks3_4 = chunks.Where(c => c.ChunkIndex == 3 || c.ChunkIndex == 4).ToList();
        Assert.All(chunks3_4, c =>
            Assert.True(
                c.Status is TranslationChunkStatus.Pending or TranslationChunkStatus.Cancelled,
                $"Chunk {c.ChunkIndex} should remain Pending or be Cancelled after operator cancel; was {c.Status}."));
    }

    [Fact]
    public async Task Cancel_PreservesCompletedOutputs()
    {
        var input = CreatePdf("preserve.pdf", 30);
        var inner = new FakeSinglePdfTranslationEngine();
        inner.WriteOutputFiles = true;

        var harness = NewHarness(
            inner: inner,
            configureOptions: o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 10; o.Chunking.MaxConcurrentChunks = 3; });
        var job = harness.NewJob("preserve.pdf", input);
        var fields = harness.NewFields();

        var first = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(first.Success);
        var allChunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var baselineOutputs = allChunks.ToDictionary(c => c.ChunkIndex, c => c.OutputPath);

        var chunk3 = allChunks.First(c => c.ChunkIndex == 3);
        chunk3.Status = TranslationChunkStatus.Pending;
        chunk3.OutputPath = null;
        chunk3.CompletedAt = null;
        await harness.ChunkStore.SaveAsync(job.Id, chunk3, CancellationToken.None);

        var replaced = new FakeSinglePdfTranslationEngine();
        replaced.AsyncResolver = async (j, f, ct) =>
        {
            var chunk = ParseChunkIndex(f.InputPath!);
            if (chunk == 3)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException) { throw; }
            }
            throw new InvalidOperationException("Other chunks should be skipped.");
        };
        harness.InnerRef = replaced;

        using var cts = new CancellationTokenSource();
        var resumeTask = harness.Engine.RunAsync(job, fields, cts.Token);
        await Task.Delay(100);
        cts.Cancel();
        await resumeTask;

        var chunksAfter = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var chunk1 = chunksAfter.First(c => c.ChunkIndex == 1);
        var chunk2 = chunksAfter.First(c => c.ChunkIndex == 2);
        Assert.Equal(TranslationChunkStatus.Completed, chunk1.Status);
        Assert.Equal(TranslationChunkStatus.Completed, chunk2.Status);
        Assert.NotNull(chunk1.OutputPath);
        Assert.NotNull(chunk2.OutputPath);
        Assert.True(File.Exists(chunk1.OutputPath!));
        Assert.True(File.Exists(chunk2.OutputPath!));
        Assert.Equal(baselineOutputs[1], chunk1.OutputPath);
        Assert.Equal(baselineOutputs[2], chunk2.OutputPath);
    }

    [Fact]
    public async Task TwoJobs_GlobalGovernorLimit()
    {
        var sharedChunks = new InMemoryTranslationChunkStore(
            id => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(_jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var sharedJobs = new FakeJobStore(_jobsDir);
        var sharedInner = new FakeSinglePdfTranslationEngine();
        sharedInner.DefaultDelay = TimeSpan.FromMilliseconds(120);

        var governor = new PeakGovernor(2);

        var harness1 = new Harness(_root, _jobsDir, sharedInner, sharedJobs, sharedChunks,
            new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance), governor, new ImmediateChunkRetryDelay(),
            o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 5; o.Chunking.MaxConcurrentChunks = 4; });

        var harness2 = new Harness(_root, _jobsDir, sharedInner, sharedJobs, sharedChunks,
            new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance), governor, new ImmediateChunkRetryDelay(),
            o => { o.Chunking.Enabled = true; o.Chunking.ChunkSizePages = 5; o.Chunking.MaxConcurrentChunks = 4; });

        var input1 = CreatePdf("g1.pdf", 10);
        var input2 = CreatePdf("g2.pdf", 10);

        var job1 = harness1.NewJob("g1.pdf", input1);
        var fields1 = harness1.NewFields();
        var job2 = harness2.NewJob("g2.pdf", input2);
        var fields2 = harness2.NewFields();

        var task1 = harness1.Engine.RunAsync(job1, fields1, CancellationToken.None);
        var task2 = harness2.Engine.RunAsync(job2, fields2, CancellationToken.None);

        var result1 = await task1;
        var result2 = await task2;

        Assert.True(result1.Success, $"job1={result1.Success} err={result1.ErrorDetail}");
        Assert.True(result2.Success, $"job2={result2.Success} err={result2.ErrorDetail}");
        Assert.Equal(2, job1.CompletedChunks);
        Assert.Equal(2, job2.CompletedChunks);
        Assert.True(sharedInner.Calls.Count >= 4, $"sharedInner.Calls={sharedInner.Calls.Count}");

        Assert.True(governor.PeakLeases <= 2, $"PeakLeases={governor.PeakLeases}");
        Assert.Equal(2, governor.PeakLeases);
    }

    [Fact]
    public async Task ProviderOverload_ChunkStartWaits()
    {
        var chunks = new List<TranslationChunk>();
        for (var i = 1; i <= 3; i++)
        {
            chunks.Add(new TranslationChunk
            {
                Id = $"chunk-{i:D4}",
                ChunkIndex = i,
                OriginalStartPage = 1,
                OriginalEndPage = 10,
                Status = TranslationChunkStatus.Pending
            });
        }

        var swap = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new ConcurrentDictionary<int, bool>();
        var twoStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance);

        Func<TranslationChunk, CancellationToken, Task<ChunkExecutionResult>> executor = async (chunk, ct) =>
        {
            started[chunk.ChunkIndex] = true;
            if (started.Count >= 2)
            {
                twoStarted.TrySetResult(true);
            }
            await swap.Task.WaitAsync(ct);
            return new ChunkExecutionResult(ChunkExecutionOutcome.Completed, "ok-" + chunk.ChunkIndex, null);
        };

        var runTask = Task.Run(() => pool.RunAsync(chunks, executor, 2, CancellationToken.None));

        await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, started.Count);
        Assert.False(runTask.IsCompleted);
        var stillPending = chunks.Select(c => c.ChunkIndex).Except(started.Keys).ToList();
        Assert.Single(stillPending);

        swap.SetResult(true);
        var executed = await runTask;
        Assert.Equal(3, executed);
        Assert.Equal(3, started.Count);
    }

    private sealed class PeakGovernor : ITranslationResourceGovernor
    {
        private readonly ITranslationResourceGovernor _inner;
        private int _currentLeases;
        private int _peakLeases;

        public PeakGovernor(int capacity)
        {
            _inner = new TranslationResourceGovernor(capacity);
        }

        public int Capacity => _inner.Capacity;
        public int Available => _inner.Available;
        public int InFlight => _inner.InFlight;
        public int PeakLeases => Volatile.Read(ref _peakLeases);

        public ITranslationResourceLease Acquire(CancellationToken cancellationToken)
        {
            var lease = _inner.Acquire(cancellationToken);
            Track();
            return new TrackedLease(lease, Release);
        }

        public async ValueTask<ITranslationResourceLease> AcquireAsync(CancellationToken cancellationToken)
        {
            var lease = await _inner.AcquireAsync(cancellationToken).ConfigureAwait(false);
            Track();
            return new TrackedLease(lease, Release);
        }

        public bool TryAcquire(out ITranslationResourceLease? lease)
        {
            if (!_inner.TryAcquire(out var inner))
            {
                lease = null;
                return false;
            }
            Track();
            lease = new TrackedLease(inner!, Release);
            return true;
        }

        private void Track()
        {
            var current = Interlocked.Increment(ref _currentLeases);
            int snapshot;
            do
            {
                snapshot = Volatile.Read(ref _peakLeases);
                if (current <= snapshot) return;
            } while (Interlocked.CompareExchange(ref _peakLeases, current, snapshot) != snapshot);
        }

        private void Release() => Interlocked.Decrement(ref _currentLeases);

        private sealed class TrackedLease : ITranslationResourceLease
        {
            private readonly ITranslationResourceLease _inner;
            private readonly Action _onDispose;
            private int _disposed;

            internal TrackedLease(ITranslationResourceLease inner, Action onDispose)
            {
                _inner = inner;
                _onDispose = onDispose;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _inner.Dispose();
                    _onDispose();
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Harness
    {
        private readonly PdfTranslationOptions _options;
        private readonly FakeJobStore _jobStore;
        private readonly SwitchableExtractor _extractor;

        public Harness(
            string root,
            string jobsDir,
            FakeSinglePdfTranslationEngine inner,
            FakeJobStore jobs,
            ITranslationChunkStore chunks,
            IChunkWorkerPool pool,
            ITranslationResourceGovernor governor,
            IChunkRetryDelay retryDelay,
            Action<PdfTranslationOptions>? configureOptions)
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

            var jobsGuard = new JobsPathGuard(jobsDir);
            var secretProvider = new FakeSensitiveValueProvider("test-key-not-real");
            var promptResolver = new PromptPathResolver();
            var promptComposer = new PromptComposer();
            var env = new StubHostEnvironment(root);
            Inner = inner;
            ChunkStore = chunks;
            Jobs = jobs;
            Merger = new FakePdfMerger();
            _extractor = new SwitchableExtractor();
            Engine = new ChunkedPdfTranslationEngine(
                inner,
                chunks,
                jobs,
                _extractor,
                Merger,
                governor,
                retryDelay,
                Microsoft.Extensions.Options.Options.Create(_options),
                Microsoft.Extensions.Options.Options.Create(new MiniMaxOptions()),
                Microsoft.Extensions.Options.Options.Create(new TechnicalContentPreservationOptions()),
                promptResolver,
                promptComposer,
                secretProvider,
                jobsGuard,
                env,
                NullLogger<ChunkedPdfTranslationEngine>.Instance,
                pool);
        }

        public ISinglePdfTranslationEngine Inner { get; private set; }
        public ITranslationChunkStore ChunkStore { get; }
        public FakeJobStore Jobs { get; }
        public FakePdfMerger Merger { get; }
        public ChunkedPdfTranslationEngine Engine { get; }
        public PdfTranslationOptions Options => _options;

        public ISinglePdfTranslationEngine InnerRef
        {
            set => Inner = value;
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
                Preservation = new TechnicalContentPreservationOptions(),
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

    private sealed class SwitchableExtractor : IPdfPageExtractor
    {
        private readonly FakePdfPageExtractor _inner = new();
        public bool ThrowOnExtract { get; set; }
        public int Extract(string sourcePath, IReadOnlyList<int> pages, string outputPath)
        {
            if (ThrowOnExtract) throw new InvalidOperationException("Simulated slice failure.");
            return _inner.Extract(sourcePath, pages, outputPath);
        }
    }
}
