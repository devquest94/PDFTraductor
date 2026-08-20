using System.Collections.Concurrent;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.PdfMerging;
using PDFTraductor.Api.Services.PhysicalPageSlicing;

namespace PDFTraductor.Tests.Fakes;

public sealed class FakeJobStore : IJobStore
{
    public ConcurrentDictionary<Guid, JobRecord> Jobs { get; } = new();
    public string JobsRoot { get; }

    public FakeJobStore(string jobsRoot = "")
    {
        JobsRoot = jobsRoot;
    }

    public string GetJobDirectory(Guid id) => Path.Combine(JobsRoot, id.ToString("N"));

    public Task<JobRecord> CreateAsync(JobRecord record, CancellationToken cancellationToken)
    {
        Jobs[record.Id] = record;
        return Task.FromResult(record);
    }

    public Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        Jobs.TryGetValue(id, out var record);
        return Task.FromResult(record);
    }

    public Task SaveAsync(JobRecord record, CancellationToken cancellationToken)
    {
        Jobs[record.Id] = record;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        Jobs.TryRemove(id, out _);
        return Task.CompletedTask;
    }
}

public sealed class FakeTranslationQueue : ITranslationQueue
{
    public List<Guid> Enqueued { get; } = new();
    public HashSet<Guid> Cancelled { get; } = new();
    public Func<Guid, Task>? OnEnqueue { get; set; }

    public int ApproxCount => Enqueued.Count;

    public ValueTask EnqueueAsync(Guid jobId, CancellationToken cancellationToken)
    {
        Enqueued.Add(jobId);
        if (OnEnqueue is not null)
        {
            return new ValueTask(OnEnqueue(jobId));
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<Guid> DequeueAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException("Use TranslationBackgroundService for queuing.");

    public bool TryCancel(Guid jobId)
    {
        Cancelled.Add(jobId);
        return true;
    }
}

public sealed class FakeSensitiveValueProvider : ISensitiveValueProvider
{
    public FakeSensitiveValueProvider(string? key = null, string model = "MiniMax-M3")
    {
        ApiKey = key;
        Model = model;
    }

    public string? ApiKey { get; set; }
    public string Model { get; set; }

    public string? GetMiniMaxApiKey() => ApiKey;
    public string GetMiniMaxModel() => Model;
}

public sealed class FakeEngine : IPdfTranslationEngine
{
    public List<TranslationRequestFields> Calls { get; } = new();
    public TranslationOutcome NextOutcome { get; set; } = new(true, null, null);

    public Task<TranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
    {
        Calls.Add(fields);
        return Task.FromResult(NextOutcome);
    }
}

public sealed class FakeEnvironment : Microsoft.Extensions.Options.IOptions<PdfTranslationOptions>
{
    public FakeEnvironment(PdfTranslationOptions value)
    {
        Value = value;
    }

    public PdfTranslationOptions Value { get; }
}

public sealed class FakeSinglePdfTranslationEngine : ISinglePdfTranslationEngine
{
    private readonly List<TranslationRequestFields> _calls = new();
    private readonly object _callsLock = new();
    public IReadOnlyList<TranslationRequestFields> Calls
    {
        get { lock (_callsLock) return _calls.ToArray(); }
    }
    public Queue<SinglePdfTranslationOutcome> Outcomes { get; } = new();
    public Func<JobRecord, TranslationRequestFields, SinglePdfTranslationOutcome>? Resolver { get; set; }
    public Func<JobRecord, TranslationRequestFields, CancellationToken, Task<SinglePdfTranslationOutcome>>? AsyncResolver { get; set; }
    public TimeSpan? DefaultDelay { get; set; }
    public bool WriteOutputFiles { get; set; } = true;

    public async Task<SinglePdfTranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
    {
        lock (_callsLock) { _calls.Add(fields); }
        if (AsyncResolver is not null)
        {
            return await AsyncResolver(job, fields, cancellationToken).ConfigureAwait(false);
        }
        if (DefaultDelay is { } d && d > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(d, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }
        }
        SinglePdfTranslationOutcome outcome;
        if (Resolver is not null)
        {
            outcome = Resolver(job, fields);
        }
        else if (Outcomes.Count > 0)
        {
            outcome = Outcomes.Dequeue();
        }
        else
        {
            var outputDir = fields.OutputDirectory;
            string? monoPath = null;
            long? outputBytes = null;
            if (!string.IsNullOrEmpty(outputDir) && WriteOutputFiles)
            {
                Directory.CreateDirectory(outputDir);
                monoPath = Path.Combine(outputDir, "output.pdf");
                var sourcePages = SafeGetSourcePages(fields.InputPath);
                WriteFakePdf(monoPath, sourcePages);
                outputBytes = new FileInfo(monoPath).Length;
            }
            outcome = new SinglePdfTranslationOutcome(true, null, monoPath, null, null, outputBytes, null, null, 0);
        }
        return outcome;
    }

    private static int SafeGetSourcePages(string? inputPath)
    {
        if (string.IsNullOrEmpty(inputPath) || !File.Exists(inputPath))
        {
            return 1;
        }
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(inputPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            return doc.PageCount;
        }
        catch
        {
            return 1;
        }
    }

    private static void WriteFakePdf(string path, int pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            return;
        }
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < Math.Max(1, pages); i++)
        {
            doc.AddPage();
        }
        doc.Save(path);
    }
}

public sealed class InMemoryTranslationChunkStore : ITranslationChunkStore
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<int, TranslationChunk>> _byJob = new();
    private readonly Func<Guid, string> _chunksRoot;
    private readonly Func<Guid, int, string> _chunkDir;

    public InMemoryTranslationChunkStore(
        Func<Guid, string>? chunksRoot = null,
        Func<Guid, int, string>? chunkDir = null)
    {
        _chunksRoot = chunksRoot ?? (id => $"/store/{id:N}/work/chunks");
        _chunkDir = chunkDir ?? ((id, idx) => $"/store/{id:N}/work/chunks/chunk-{idx:D4}");
    }

    public string GetChunksRoot(Guid jobId) => _chunksRoot(jobId);
    public string GetChunkDirectory(Guid jobId, int chunkIndex) => _chunkDir(jobId, chunkIndex);

    public Task<TranslationChunk?> GetAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken)
    {
        if (_byJob.TryGetValue(jobId, out var map) && map.TryGetValue(chunkIndex, out var chunk))
        {
            return Task.FromResult<TranslationChunk?>(chunk);
        }
        return Task.FromResult<TranslationChunk?>(null);
    }

    public Task SaveAsync(Guid jobId, TranslationChunk chunk, CancellationToken cancellationToken)
    {
        var map = _byJob.GetOrAdd(jobId, _ => new ConcurrentDictionary<int, TranslationChunk>());
        map[chunk.ChunkIndex] = chunk;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TranslationChunk>> ListAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (_byJob.TryGetValue(jobId, out var map))
        {
            var sorted = map.Values.OrderBy(c => c.ChunkIndex).ToList();
            return Task.FromResult<IReadOnlyList<TranslationChunk>>(sorted);
        }
        return Task.FromResult<IReadOnlyList<TranslationChunk>>(Array.Empty<TranslationChunk>());
    }

    public Task DeleteAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken)
    {
        if (_byJob.TryGetValue(jobId, out var map))
        {
            map.TryRemove(chunkIndex, out _);
        }
        return Task.CompletedTask;
    }
}

public sealed class FakePdfPageExtractor : IPdfPageExtractor
{
    public int Extract(string sourcePath, IReadOnlyList<int> pages, string outputPath)
    {
        if (string.IsNullOrEmpty(sourcePath))
        {
            throw new ArgumentException("Source path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrEmpty(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var pagesToWrite = (pages is null || pages.Count == 0)
            ? null
            : pages.OrderBy(p => p).ToArray();

        using var src = PdfSharp.Pdf.IO.PdfReader.Open(sourcePath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        using var target = new PdfSharp.Pdf.PdfDocument();
        if (pagesToWrite is null)
        {
            foreach (var p in src.Pages)
            {
                target.AddPage(p);
            }
        }
        else
        {
            foreach (var p in pagesToWrite)
            {
                if (p < 1 || p > src.PageCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(pages), $"Page {p} is outside 1..{src.PageCount}.");
                }
                target.AddPage(src.Pages[p - 1]);
            }
        }
        var written = target.PageCount;
        target.Save(outputPath);
        return written;
    }
}

public sealed class FakePdfMerger : IPdfMerger
{
    public int LastTotalPages { get; private set; }
    public string? LastOutputPath { get; private set; }
    public List<string> LastSources { get; } = new();
    public Func<IReadOnlyList<string>, string, int>? Resolver { get; set; }
    public PdfMergeException? ThrowOnMerge { get; set; }
    public bool WriteOutputFile { get; set; } = true;

    public int Merge(IReadOnlyList<string> sourcePaths, string outputPath)
        => Merge(sourcePaths, outputPath, CancellationToken.None);

    public int Merge(IReadOnlyList<string> sourcePaths, string outputPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ThrowOnMerge is not null)
        {
            throw ThrowOnMerge;
        }
        LastSources.Clear();
        LastSources.AddRange(sourcePaths);
        if (Resolver is not null)
        {
            LastTotalPages = Resolver(sourcePaths, outputPath);
        }
        else
        {
            LastTotalPages = 0;
            foreach (var src in sourcePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var doc = PdfSharp.Pdf.IO.PdfReader.Open(src, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                LastTotalPages += doc.PageCount;
            }
        }
        LastOutputPath = outputPath;
        if (WriteOutputFile)
        {
            WriteFakePdf(outputPath, LastTotalPages);
        }
        return LastTotalPages;
    }

    private static void WriteFakePdf(string path, int pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < Math.Max(1, pages); i++)
        {
            doc.AddPage();
        }
        doc.Save(path);
    }
}

public sealed class ImmediateChunkRetryDelay : IChunkRetryDelay
{
    public List<int> Calls { get; } = new();

    public TimeSpan ComputeDelay(int attemptNumber) => TimeSpan.Zero;

    public Task WaitAsync(int attemptNumber, CancellationToken cancellationToken)
    {
        Calls.Add(attemptNumber);
        return Task.CompletedTask;
    }
}
