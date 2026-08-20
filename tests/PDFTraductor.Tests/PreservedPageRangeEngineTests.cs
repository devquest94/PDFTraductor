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

public class PreservedPageRangeEngineTests : IDisposable
{
    private readonly string _root;
    private readonly string _inputDir;
    private readonly string _jobsDir;

    public PreservedPageRangeEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_preserve_" + Guid.NewGuid().ToString("N"));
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

    private static void CreateSourcePdf(string path, int pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            doc.AddPage();
        }
        doc.Save(path);
    }

    private PreserveHarness NewHarness(
        Action<PdfTranslationOptions>? configureOptions = null,
        IPdfMerger? merger = null)
    {
        return new PreserveHarness(
            _root,
            _jobsDir,
            merger ?? new RealPdfMerger(),
            configureOptions);
    }

    [Fact]
    public async Task PreserveRanges_NormalizesOverlaps_PlannersMerge()
    {
        var planner = new PreservedPageRangePlanner();
        var result = planner.Normalize(
            new[] { new PageRange(8, 12), new PageRange(10, 15) },
            null,
            100);
        Assert.Single(result);
        Assert.Equal(new PageRange(8, 15), result[0]);
    }

    [Fact]
    public async Task PreserveRanges_IntersectsRequestedSubset()
    {
        var planner = new PreservedPageRangePlanner();
        var requested = Enumerable.Range(1, 100).ToArray();
        var result = planner.Normalize(
            new[] { new PageRange(8, 12), new PageRange(808, 827) },
            requested,
            1000);
        Assert.Single(result);
        Assert.Equal(new PageRange(8, 12), result[0]);
    }

    [Fact]
    public async Task PreserveRanges_AppearInFinalPosition()
    {
        var input = Path.Combine(_inputDir, "doc.pdf");
        CreateSourcePdf(input, 10);
        var harness = NewHarness(configureOptions: o =>
        {
            o.Chunking.PreserveOriginalPageRanges = new List<string> { "1-3" };
            o.Chunking.ChunkSizePages = 5;
        });
        var job = harness.NewJob("doc.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success, $"Outcome failure: {outcome.ErrorDetail}");
        var mergedPath = outcome.MonoOutputPath!;
        Assert.True(File.Exists(mergedPath));

        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(mergedPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Equal(10, doc.PageCount);

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var passthrough = chunks.Where(c => c.Status == TranslationChunkStatus.OriginalPassthrough).ToList();
        Assert.Single(passthrough);
        Assert.Equal(new PageRange(1, 3), new PageRange(passthrough[0].OriginalStartPage, passthrough[0].OriginalEndPage));
        Assert.True(File.Exists(passthrough[0].OutputPath!));
        var translated = chunks.Where(c => c.Status == TranslationChunkStatus.Completed).ToList();
        Assert.Equal(2, translated.Count);
        Assert.Equal(new PageRange(4, 8), new PageRange(translated[0].OriginalStartPage, translated[0].OriginalEndPage));
        Assert.Equal(new PageRange(9, 10), new PageRange(translated[1].OriginalStartPage, translated[1].OriginalEndPage));
    }

    [Fact]
    public async Task PreserveRanges_DoNotChangeFinalPageCount()
    {
        var input = Path.Combine(_inputDir, "doc.pdf");
        CreateSourcePdf(input, 30);
        var harness = NewHarness(configureOptions: o =>
        {
            o.Chunking.PreserveOriginalPageRanges = new List<string> { "8-12" };
            o.Chunking.ChunkSizePages = 5;
        });
        var job = harness.NewJob("doc.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var byStatus = chunks.GroupBy(c => c.Status).ToDictionary(g => g.Key, g => g.Count());
        Assert.True(outcome.Success, $"Outcome failure: {outcome.ErrorDetail}; TotalChunks={job.TotalChunks}; Completed={job.CompletedChunks}; Failed={job.FailedChunks}; Chunks={string.Join(",", chunks.Select(c => $"{c.ChunkIndex}:{c.Status}:{c.OriginalStartPage}-{c.OriginalEndPage}"))}; ByStatus={string.Join(",", byStatus.Select(kv => $"{kv.Key}={kv.Value}"))}");
        var mergedPath = outcome.MonoOutputPath!;
        Assert.True(File.Exists(mergedPath));
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(mergedPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Equal(30, doc.PageCount);
        Assert.All(chunks, c => Assert.True(c.Status == TranslationChunkStatus.Completed || c.Status == TranslationChunkStatus.OriginalPassthrough, $"Chunk {c.ChunkIndex} status={c.Status}"));
        Assert.Equal(6, job.TotalChunks);
        Assert.Equal(6, job.CompletedChunks);
        Assert.Equal(7, chunks.Count);
    }

    [Fact]
    public async Task TranslatedAndOriginalSegments_MergeInCorrectOrder()
    {
        var input = Path.Combine(_inputDir, "doc.pdf");
        CreateSourcePdf(input, 20);
        var merger = new RecordingMerger();
        var harness = NewHarness(
            configureOptions: o =>
            {
                o.Chunking.PreserveOriginalPageRanges = new List<string> { "5-7" };
                o.Chunking.ChunkSizePages = 4;
            },
            merger: merger);

        var job = harness.NewJob("doc.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success, $"Outcome failure: {outcome.ErrorDetail}");
        var mergedPath = outcome.MonoOutputPath!;
        Assert.True(File.Exists(mergedPath));
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(mergedPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Equal(20, doc.PageCount);

        Assert.NotNull(merger.LastSources);
        Assert.Equal(6, merger.LastSources!.Count);

        var sizes = merger.LastSources!.Select(GetPageCount).ToList();
        Assert.Equal(new[] { 4, 3, 4, 4, 4, 1 }, sizes);

        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var orderedChunks = chunks.OrderBy(c => c.OriginalStartPage).ToList();
        Assert.Equal(1, orderedChunks[0].OriginalStartPage);
        Assert.Equal(4, orderedChunks[0].OriginalEndPage);
        Assert.Equal(TranslationChunkStatus.Completed, orderedChunks[0].Status);
        Assert.Equal(5, orderedChunks[1].OriginalStartPage);
        Assert.Equal(7, orderedChunks[1].OriginalEndPage);
        Assert.Equal(TranslationChunkStatus.OriginalPassthrough, orderedChunks[1].Status);
        Assert.Equal(8, orderedChunks[2].OriginalStartPage);
        Assert.Equal(11, orderedChunks[2].OriginalEndPage);
        Assert.Equal(12, orderedChunks[3].OriginalStartPage);
        Assert.Equal(15, orderedChunks[3].OriginalEndPage);
        Assert.Equal(16, orderedChunks[4].OriginalStartPage);
        Assert.Equal(19, orderedChunks[4].OriginalEndPage);
        Assert.Equal(20, orderedChunks[5].OriginalStartPage);
        Assert.Equal(20, orderedChunks[5].OriginalEndPage);
    }

    [Fact]
    public async Task PreserveRanges_Empty_FallsBackToFullTranslation()
    {
        var input = Path.Combine(_inputDir, "doc.pdf");
        CreateSourcePdf(input, 15);
        var harness = NewHarness(configureOptions: o =>
        {
            o.Chunking.PreserveOriginalPageRanges = new List<string>();
            o.Chunking.ChunkSizePages = 5;
        });
        var job = harness.NewJob("doc.pdf", input);
        var fields = harness.NewFields();

        var outcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);

        Assert.True(outcome.Success, $"Outcome failure: {outcome.ErrorDetail}");
        var mergedPath = outcome.MonoOutputPath!;
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(mergedPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Equal(15, doc.PageCount);
        var chunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        Assert.All(chunks, c => Assert.Equal(TranslationChunkStatus.Completed, c.Status));
        Assert.DoesNotContain(chunks, c => c.Status == TranslationChunkStatus.OriginalPassthrough);
    }

    [Fact]
    public async Task PreserveRanges_InvalidRange_Throws()
    {
        var planner = new PreservedPageRangePlanner();
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.ParseAndNormalize(
            new List<string> { "8-12", "200-300" },
            null,
            100));
    }

    [Fact]
    public async Task PreserveRanges_InvalidParse_Throws()
    {
        var planner = new PreservedPageRangePlanner();
        Assert.Throws<FormatException>(() => planner.ParseAndNormalize(
            new List<string> { "abc" },
            null,
            100));
    }

    [Fact]
    public async Task PreserveRanges_PassthroughChunks_PersistAcrossInvocations()
    {
        var input = Path.Combine(_inputDir, "doc.pdf");
        CreateSourcePdf(input, 20);
        var harness = NewHarness(configureOptions: o =>
        {
            o.Chunking.PreserveOriginalPageRanges = new List<string> { "5-7" };
            o.Chunking.ChunkSizePages = 4;
            o.Chunking.MaxChunkAttempts = 1;
        });
        var job = harness.NewJob("doc.pdf", input);
        var fields = harness.NewFields();

        var firstOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(firstOutcome.Success, $"First outcome failure: {firstOutcome.ErrorDetail}");
        var allChunks = await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None);
        var passthrough = allChunks.FirstOrDefault(c => c.Status == TranslationChunkStatus.OriginalPassthrough);
        Assert.NotNull(passthrough);
        var passthroughPath = passthrough!.OutputPath;
        Assert.True(File.Exists(passthroughPath!));

        var secondOutcome = await harness.Engine.RunAsync(job, fields, CancellationToken.None);
        Assert.True(secondOutcome.Success, $"Second outcome failure: {secondOutcome.ErrorDetail}");
        Assert.Equal(firstOutcome.MonoOutputPath, secondOutcome.MonoOutputPath);
        var passthroughAfter = (await harness.ChunkStore.ListAsync(job.Id, CancellationToken.None))
            .First(c => c.Status == TranslationChunkStatus.OriginalPassthrough);
        Assert.Equal(passthroughPath, passthroughAfter.OutputPath);
    }

    private static int GetPageCount(string path)
    {
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        return doc.PageCount;
    }

    private sealed class PreserveHarness
    {
        private readonly PdfTranslationOptions _options;
        private readonly TechnicalContentPreservationOptions _preservation;
        private readonly FakeJobStore _jobStore;

        public PreserveHarness(
            string root,
            string jobsDir,
            IPdfMerger merger,
            Action<PdfTranslationOptions>? configureOptions)
        {
            var promptFile = Path.Combine(root, "prompt-stub.txt");
            File.WriteAllText(promptFile, "stub prompt");
            _options = new PdfTranslationOptions
            {
                PromptPath = promptFile,
                Chunking = new ChunkingOptions()
            };
            configureOptions?.Invoke(_options);
            _preservation = new TechnicalContentPreservationOptions();

            var jobsGuard = new JobsPathGuard(jobsDir);
            var secretProvider = new FakeSensitiveValueProvider("k");
            var promptResolver = new PromptPathResolver();
            var promptComposer = new PromptComposer();
            var env = new StubHostEnvironment(root);
            Inner = new TrackingSinglePdfTranslationEngine();
            Merger = merger;
            ChunkStore = new InMemoryTranslationChunkStore(
                id => Path.Combine(jobsDir, id.ToString("N"), "work", "chunks"),
                (id, idx) => Path.Combine(jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
            _jobStore = new FakeJobStore(jobsDir);
            Jobs = _jobStore;
            var extractor = new FakePdfPageExtractor();
            var governor = new TranslationResourceGovernor(1);
            var retryDelay = new ImmediateChunkRetryDelay();
            var workerPool = new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance);
            Engine = new ChunkedPdfTranslationEngine(
                Inner,
                ChunkStore,
                _jobStore,
                extractor,
                merger,
                governor,
                retryDelay,
                Options.Create(_options),
                Options.Create(new MiniMaxOptions()),
                Options.Create(_preservation),
                promptResolver,
                promptComposer,
                secretProvider,
                jobsGuard,
                env,
                NullLogger<ChunkedPdfTranslationEngine>.Instance,
                workerPool);
        }

        public ISinglePdfTranslationEngine Inner { get; }
        public IPdfMerger Merger { get; }
        public ITranslationChunkStore ChunkStore { get; }
        public FakeJobStore Jobs { get; }
        public ChunkedPdfTranslationEngine Engine { get; }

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

        public TranslationRequestFields NewFields()
        {
            return new TranslationRequestFields
            {
                SourceLanguage = "en",
                TargetLanguage = "es",
                Pages = null,
                Threads = _options.Threads,
                Service = _options.TranslationService,
                PromptPath = _options.PromptPath,
                Preservation = _preservation,
                SkipSubsetFonts = _options.SkipSubsetFonts
            };
        }
    }

    private sealed class TrackingSinglePdfTranslationEngine : ISinglePdfTranslationEngine
    {
        public Task<SinglePdfTranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
        {
            var sourcePath = fields.InputPath;
            var outputDir = fields.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, "translated.pdf");
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            {
                return Task.FromResult(new SinglePdfTranslationOutcome(
                    Success: false,
                    ErrorDetail: "no input",
                    MonoOutputPath: null,
                    PagesCompletedObserved: null,
                    LastObservedPhaseProgress: null,
                    OutputSizeBytes: null,
                    PeakWorkingSetMb: null,
                    CpuTimeMs: null,
                    ExitCode: -1));
            }
            using var src = PdfSharp.Pdf.IO.PdfReader.Open(sourcePath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            using var dst = new PdfSharp.Pdf.PdfDocument();
            for (var i = 0; i < src.PageCount; i++)
            {
                dst.AddPage(src.Pages[i]);
            }
            dst.Save(outputPath);
            return Task.FromResult(new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: outputPath,
                PagesCompletedObserved: src.PageCount,
                LastObservedPhaseProgress: 100.0,
                OutputSizeBytes: new FileInfo(outputPath).Length,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0));
        }
    }

    private sealed class RealPdfMerger : IPdfMerger
    {
        public int Merge(IReadOnlyList<string> sourcePaths, string outputPath)
            => Merge(sourcePaths, outputPath, CancellationToken.None);

        public int Merge(IReadOnlyList<string> sourcePaths, string outputPath, CancellationToken cancellationToken)
        {
            if (sourcePaths.Count == 0)
            {
                throw new InvalidOperationException("no sources");
            }
            var expected = 0;
            foreach (var src in sourcePaths)
            {
                using var d = PdfSharp.Pdf.IO.PdfReader.Open(src, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                expected += d.PageCount;
            }
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var temp = outputPath + ".tmp";
            using (var target = new PdfSharp.Pdf.PdfDocument())
            {
                foreach (var src in sourcePaths)
                {
                    using var s = PdfSharp.Pdf.IO.PdfReader.Open(src, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                    for (var i = 0; i < s.PageCount; i++)
                    {
                        target.AddPage(s.Pages[i]);
                    }
                }
                target.Save(temp);
            }
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
            File.Move(temp, outputPath);
            return expected;
        }
    }

    private sealed class RecordingMerger : IPdfMerger
    {
        public List<string>? LastSources { get; private set; }

        public int Merge(IReadOnlyList<string> sourcePaths, string outputPath)
            => Merge(sourcePaths, outputPath, CancellationToken.None);

        public int Merge(IReadOnlyList<string> sourcePaths, string outputPath, CancellationToken cancellationToken)
        {
            LastSources = sourcePaths.ToList();
            return new RealPdfMerger().Merge(sourcePaths, outputPath, cancellationToken);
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
